"""Strict one-host HTTPS transport for the optional synthetic event pilot.

Default construction is used only by explicitly enabled Lambda roles. Tests
inject DNS/dial/TLS collaborators; nothing probes an external URL in tests.
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor, TimeoutError as FutureTimeout
from dataclasses import dataclass
import http.client
import ipaddress
import re
import socket
import ssl
import time
from urllib.parse import urlsplit


class WebhookError(Exception):
    def __init__(self, reason):
        super().__init__(reason)
        self.reason = reason


@dataclass(frozen=True)
class Target:
    url: str
    host: str
    path: str


@dataclass(frozen=True)
class HttpResult:
    status: int
    body: bytes


_DNS = re.compile(r"(?=.{1,253}\Z)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+\Z")
# Additional special-purpose exclusions beyond Python's is_global.
_BLOCKED = tuple(ipaddress.ip_network(x) for x in (
    "0.0.0.0/8", "100.64.0.0/10", "192.0.0.0/24", "192.0.2.0/24",
    "192.88.99.0/24", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
    "224.0.0.0/4", "240.0.0.0/4", "64:ff9b::/96", "64:ff9b:1::/48",
    "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
))


def validate_host(host):
    if type(host) is not str or not _DNS.fullmatch(host):
        raise WebhookError("unsafe_destination")
    try:
        ipaddress.ip_address(host)
    except ValueError:
        return host
    raise WebhookError("unsafe_destination")


def validate_target(url, allowed_host):
    allowed_host = validate_host(allowed_host)
    if type(url) is not str or not 1 <= len(url) <= 2048 or not url.isascii() or "\\" in url or "#" in url:
        raise WebhookError("unsafe_destination")
    if any(ord(c) < 33 or ord(c) == 127 for c in url):
        raise WebhookError("unsafe_destination")
    try:
        target = urlsplit(url)
        host, port = target.hostname, target.port
        if (target.scheme != "https" or host != allowed_host or port not in (None, 443)
                or target.username is not None or target.password is not None or target.fragment
                or target.netloc not in (host, host + ":443")):
            raise WebhookError("unsafe_destination")
    except ValueError:
        raise WebhookError("unsafe_destination") from None
    path = target.path or "/"
    if not path.startswith("/") or path.startswith("//"):
        raise WebhookError("unsafe_destination")
    if target.query:
        path += "?" + target.query
    # Canonical identity normalizes the optional :443, not opaque path/query.
    return Target("https://" + host + path, host, path)


def public_address(value):
    try:
        ip = ipaddress.ip_address(value)
        if isinstance(ip, ipaddress.IPv6Address) and ip.ipv4_mapped is not None:
            ip = ip.ipv4_mapped
        if (not ip.is_global or ip.is_multicast or ip.is_private or ip.is_loopback
                or ip.is_unspecified or ip.is_link_local or ip.is_reserved):
            return None
        if isinstance(ip, ipaddress.IPv6Address) and ip not in ipaddress.ip_network("2000::/3"):
            return None
        if any(ip.version == subnet.version and ip in subnet for subnet in _BLOCKED):
            return None
        return str(ip)
    except (ValueError, TypeError):
        return None


def _system_resolve(host):
    # No URL fetch or ambient proxy, only bounded DNS resolution when an
    # authorized real subscription request is actually being handled.
    pool = ThreadPoolExecutor(max_workers=1)
    future = pool.submit(socket.getaddrinfo, host, 443, 0, socket.SOCK_STREAM, socket.IPPROTO_TCP)
    try:
        rows = future.result(timeout=2)
        return [r[4][0] for r in rows]
    except FutureTimeout:
        raise WebhookError("timeout") from None
    except OSError:
        raise WebhookError("dns_failed") from None
    finally:
        pool.shutdown(wait=False, cancel_futures=True)


def _dial_numeric(address, timeout):
    # Never resolve the hostname again or use a proxy: connect exact validated IP.
    ip = ipaddress.ip_address(address)
    family = socket.AF_INET if ip.version == 4 else socket.AF_INET6
    sock = socket.socket(family, socket.SOCK_STREAM)
    try:
        sock.settimeout(timeout)
        sock.connect((str(ip), 443) if ip.version == 4 else (str(ip), 443, 0, 0))
        return sock
    except Exception:
        sock.close()
        raise


class SafeWebhook:
    def __init__(self, allowed_host, *, resolver=None, dial=None, context=None):
        self.allowed_host = validate_host(allowed_host)
        self.resolve = resolver or _system_resolve
        self.dial = dial or _dial_numeric
        self.context = context or ssl.create_default_context()
        if not self.context.check_hostname or self.context.verify_mode != ssl.CERT_REQUIRED:
            raise WebhookError("unsafe_tls")

    def post(self, url, body, headers, *, read_limit=0, not_after=None):
        target = validate_target(url, self.allowed_host)
        if (type(body) is not bytes or not 0 < len(body) <= 4096 or not 0 <= read_limit <= 4096):
            raise WebhookError("invalid_payload")
        allowed = {"content-type", "webhook-id", "webhook-timestamp", "webhook-signature",
                   "x-mcp-subscription-id"}
        if set(k.lower() for k in headers) != allowed or len(headers) != len(allowed):
            raise WebhookError("invalid_payload")
        if any(type(v) is not str or not v.isascii() or any(ord(c)<32 or ord(c)==127 for c in v)
               for v in headers.values()):
            raise WebhookError("invalid_payload")
        if not_after is not None and (type(not_after) is not int or time.time() >= not_after):
            raise WebhookError("authority_expired")
        remaining = 7 if not_after is None else min(7,not_after-time.time())
        deadline = time.monotonic() + remaining
        values = self.resolve(target.host)
        if not values or len(values) > 32:
            raise WebhookError("dns_failed")
        addresses = [public_address(v) for v in values]
        if any(v is None for v in addresses):
            raise WebhookError("unsafe_destination")
        # Verify every answer prior to dialing any. TLS original hostname/SNI.
        tls = None
        for address in dict.fromkeys(addresses):
            timeout = deadline - time.monotonic()
            if timeout <= 0:
                raise WebhookError("timeout")
            raw = None
            try:
                raw = self.dial(address, min(timeout, 3))
                raw.settimeout(min(deadline-time.monotonic(), 3))
                tls = self.context.wrap_socket(raw, server_hostname=target.host)
                raw = None
                break
            except ssl.SSLCertVerificationError:
                raise WebhookError("tls_verification_failed") from None
            except (OSError, ValueError):
                pass
            finally:
                if raw is not None:
                    raw.close()
        if tls is None:
            raise WebhookError("connect_failed")
        # HTTPConnection uses preconnected TLS socket, never resolves or redirects.
        conn = http.client.HTTPConnection(target.host, 443, timeout=max(.01, deadline-time.monotonic()))
        conn.sock = tls
        try:
            tls.settimeout(max(.01, deadline-time.monotonic()))
            if not_after is not None and time.time() >= not_after:
                raise WebhookError("authority_expired")
            conn.request("POST", target.path, body, {**headers, "Connection":"close"})
            reply = conn.getresponse()
            if 300 <= reply.status < 400:
                raise WebhookError("redirect")
            if not read_limit:
                # No response text is used for normal notifications.
                return HttpResult(reply.status, b"")
            result = bytearray()
            while len(result) <= read_limit and not reply.isclosed():
                remaining = deadline-time.monotonic()
                if remaining <= 0:
                    raise WebhookError("timeout")
                # HTTPResponse owns its file; its underlying deadline remains bounded
                # by the Lambda hard timeout even if Connection: close detached sock.
                tls.settimeout(remaining)
                data = reply.read1(min(512, read_limit+1-len(result)))
                if not data:
                    break
                result.extend(data)
            if len(result)>read_limit:
                raise WebhookError("response_too_large")
            return HttpResult(reply.status, bytes(result))
        except TimeoutError:
            raise WebhookError("timeout") from None
        except (OSError, http.client.HTTPException, ValueError):
            raise WebhookError("delivery_failed") from None
        finally:
            conn.close()
            tls.close()
