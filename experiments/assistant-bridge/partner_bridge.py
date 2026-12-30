"""Local synthetic partner bridge, not an Internet-facing or production service."""
from __future__ import annotations

import contextlib
import datetime as dt
import hashlib
import hmac
import json
import math
import re
import sqlite3
import time
import uuid
from dataclasses import dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

PARTNER = "fumibato-probe"
KIND = "bridge_probe"
CHANNEL = "hagoromo-partner-result"
EVENT = "assistant.result.created"
TTL = 1800
MAX_ROWS = 128
MAX_BODY = 8192
VERSION = "2026-07-28"
LEGACY = ("2025-11-25", "2025-06-18", "2025-03-26")
META_VERSION = "io.modelcontextprotocol/protocolVersion"
META_CAPABILITIES = "io.modelcontextprotocol/clientCapabilities"
META_CLIENT = "io.modelcontextprotocol/clientInfo"
META_SERVER = "io.modelcontextprotocol/serverInfo"
SERVER = {"name": "partner-bridge-probe", "version": "0.1.0"}
TOKEN = re.compile(r"[A-Za-z0-9_-]{32,128}\Z", re.ASCII)
PING = re.compile(r"PING:[A-F0-9]{32}\Z", re.ASCII)
STAMP = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\Z", re.ASCII)
UUID = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\Z", re.ASCII)
DIGEST = re.compile(r"[a-f0-9]{64}\Z", re.ASCII)


class Rejected(Exception):
    """Only fixed safe error codes escape the local service."""
    def __init__(self, code: str):
        self.code = code
        super().__init__(code)


def need(condition, code="invalid_arguments"):
    if not condition:
        raise Rejected(code)


def exact(value, keys):
    need(type(value) is dict and set(value) == set(keys))
    return value


def identifier(value):
    need(type(value) is str and UUID.fullmatch(value) and uuid.UUID(value).int != 0)
    return value


def timestamp(value):
    need(type(value) is str and STAMP.fullmatch(value))
    try:
        return int(dt.datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ")
                   .replace(tzinfo=dt.timezone.utc).timestamp())
    except (OverflowError, ValueError):
        raise Rejected("invalid_arguments") from None


def canonical(value):
    return json.dumps(value, ensure_ascii=True, sort_keys=True,
                      separators=(",", ":"), allow_nan=False)


def digest(value):
    return hashlib.sha256(canonical(value).encode("ascii")).hexdigest()


def load_json(data):
    def pairs(entries):
        item = {}
        for key, val in entries:
            need(key not in item, "invalid_json")
            item[key] = val
        return item

    def constant(_):
        raise Rejected("invalid_json")
    try:
        obj = json.loads(data.decode("utf-8", "strict"), object_pairs_hook=pairs,
                         parse_constant=constant)
        # Bounded structure and JSON's interoperable integer range.
        todo = [(obj, 0)]
        count = 0
        while todo:
            item, depth = todo.pop()
            count += 1
            need(count <= 512 and depth <= 12, "invalid_json")
            if type(item) is dict:
                todo.extend((v, depth + 1) for v in item.values())
            elif type(item) is list:
                todo.extend((v, depth + 1) for v in item)
            elif type(item) is int:
                need(abs(item) <= (1 << 53) - 1, "invalid_json")
            elif type(item) is float:
                raise Rejected("invalid_json")
        return obj
    except (UnicodeError, ValueError, RecursionError, OverflowError):
        raise Rejected("invalid_json") from None


@dataclass(frozen=True)
class Grant:
    role: str
    secret_hash: bytes
    expires: float

    @classmethod
    def from_token(cls, role, token, expires):
        need(role in ("dot", "bot") and type(token) is str and TOKEN.fullmatch(token)
             and type(expires) in (int, float) and math.isfinite(expires))
        return cls(role, hashlib.sha256(token.encode("ascii")).digest(), expires)

    def active(self, now):
        need(now < self.expires, "grant_expired")


class Grants:
    def __init__(self, dot, bot):
        need(dot.role == "dot" and bot.role == "bot")
        need(not hmac.compare_digest(dot.secret_hash, bot.secret_hash), "duplicate_grant")
        self._grants = (dot, bot)

    def authenticate(self, header, role, now):
        need(type(header) is str and header.startswith("Bearer "), "unauthorized")
        token = header[7:]
        need(TOKEN.fullmatch(token), "unauthorized")
        candidate = hashlib.sha256(token.encode("ascii")).digest()
        matches = [hmac.compare_digest(g.secret_hash, candidate) for g in self._grants]
        need(any(matches), "unauthorized")
        grant = self._grants[matches.index(True)]
        need(grant.role == role, "forbidden")
        grant.active(now)
        return grant


class Ledger:
    """Fixture-only persistent state. SQLite serializes all mutation and checks.

    No path is openable through tools. No network sender exists. A claim marks
    outcome unknown before the hypothetical external send, making a crash
    observe-only; acceptance is merely an operator-side observation.
    """
    def __init__(self, path: Path, clock=time.time):
        self.path = str(path)
        self.clock = clock
        with self.connect() as c:
            c.executescript("""
                CREATE TABLE IF NOT EXISTS requests (
                    request_id TEXT PRIMARY KEY, partner TEXT NOT NULL,
                    kind TEXT NOT NULL, query TEXT NOT NULL,
                    expires_at TEXT NOT NULL, expires INTEGER NOT NULL,
                    input_digest TEXT NOT NULL,
                    dispatch_state TEXT NOT NULL CHECK(dispatch_state IN ('ready','unknown','accepted')),
                    result_id TEXT UNIQUE, result TEXT, result_digest TEXT,
                    CHECK ((result_id IS NULL AND result IS NULL AND result_digest IS NULL)
                           OR (result_id IS NOT NULL AND result IS NOT NULL AND result_digest IS NOT NULL))
                );
                CREATE TABLE IF NOT EXISTS result_outbox (
                    request_id TEXT PRIMARY KEY REFERENCES requests(request_id),
                    result_id TEXT NOT NULL UNIQUE,
                    event_name TEXT NOT NULL, event_data TEXT NOT NULL
                );
            """)

    @contextlib.contextmanager
    def connect(self):
        with contextlib.closing(sqlite3.connect(self.path, timeout=3,
                      isolation_level=None)) as c:
            c.row_factory = sqlite3.Row
            c.execute("PRAGMA foreign_keys=ON")
            c.execute("PRAGMA synchronous=FULL")
            yield c

    @contextlib.contextmanager
    def transaction(self, grant=None, role=None):
        with self.connect() as c:
            c.execute("BEGIN IMMEDIATE")
            try:
                now = self.clock()
                if role is not None:
                    need(isinstance(grant, Grant) and grant.role == role, "forbidden")
                    grant.active(now)
                yield c, now
                c.execute("COMMIT")
            except BaseException:
                c.execute("ROLLBACK")
                raise

    @staticmethod
    def row(c, request_id):
        row = c.execute("SELECT * FROM requests WHERE request_id=?", (request_id,)).fetchone()
        need(row is not None and row["partner"] == PARTNER and row["kind"] == KIND,
             "not_found")
        return row

    @staticmethod
    def status(row, now):
        state = ("completed" if row["result_id"] else
                 "expired" if now >= row["expires"] else "pending")
        return {"request_id": row["request_id"], "input_digest": row["input_digest"],
                "state": state, "dispatch_state": row["dispatch_state"],
                "result_id": row["result_id"], "expires_at": row["expires_at"]}

    @staticmethod
    def receipt(row):
        return {"request_id": row["request_id"], "result_id": row["result_id"],
                "result_digest": row["result_digest"], "stored": True}

    def create(self, args, grant):
        exact(args, ["request_id", "partner", "kind", "query", "expires_at"])
        rid = identifier(args["request_id"])
        need(args["partner"] == PARTNER and args["kind"] == KIND)
        need(type(args["query"]) is str and PING.fullmatch(args["query"]))
        expires = timestamp(args["expires_at"])
        input_digest = digest(args)
        with self.transaction(grant, "dot") as (c, now):
            old = c.execute("SELECT * FROM requests WHERE request_id=?", (rid,)).fetchone()
            if old:
                need(old["input_digest"] == input_digest, "conflict")
                return self.status(old, now)
            need(now < expires <= now + TTL, "invalid_expiry")
            need(c.execute("SELECT count(*) FROM requests").fetchone()[0] < MAX_ROWS,
                 "ledger_full")
            need(c.execute("SELECT count(*) FROM requests WHERE result_id IS NULL AND expires>?",
                           (now,)).fetchone()[0] == 0, "busy")
            c.execute("""INSERT INTO requests
                (request_id,partner,kind,query,expires_at,expires,input_digest,dispatch_state)
                VALUES (?,?,?,?,?,?,?,'ready')""",
                      (rid, PARTNER, KIND, args["query"], args["expires_at"], expires, input_digest))
            return self.status(self.row(c, rid), now)

    def request_status(self, args, grant):
        rid = identifier(exact(args, ["request_id"])["request_id"])
        with self.transaction(grant, "dot") as (c, now):
            return self.status(self.row(c, rid), now)

    def request_get(self, args, grant):
        rid = identifier(exact(args, ["request_id"])["request_id"])
        with self.transaction(grant, "bot") as (c, now):
            row = self.row(c, rid)
            need(now < row["expires"], "expired")
            need(row["result_id"] is None, "completed")
            return {k: row[k] for k in
                    ("request_id", "partner", "kind", "query", "expires_at", "input_digest")}

    def submit(self, args, grant):
        exact(args, ["request_id", "result_id", "result"])
        rid, result_id = identifier(args["request_id"]), identifier(args["result_id"])
        body = exact(args["result"], ["kind", "input_digest", "response"])
        need(body["kind"] == KIND and type(body["input_digest"]) is str
             and DIGEST.fullmatch(body["input_digest"]))
        need(type(body["response"]) is str and
             re.fullmatch(r"PONG:[A-F0-9]{32}", body["response"], re.ASCII))
        body_digest = digest(body)
        with self.transaction(grant, "bot") as (c, now):
            row = self.row(c, rid)
            # Idempotent replay retrieves an already committed receipt even
            # after request expiry; it makes no new result or event.
            if row["result_id"]:
                need(row["result_id"] == result_id and row["result_digest"] == body_digest,
                     "conflict")
                return self.receipt(row)
            need(now < row["expires"], "expired")
            need(body["input_digest"] == row["input_digest"] and
                 body["response"] == "PONG:" + row["query"][5:], "correlation_mismatch")
            need(not c.execute("SELECT 1 FROM requests WHERE result_id=?", (result_id,)).fetchone(),
                 "conflict")
            c.execute("UPDATE requests SET result_id=?, result=?, result_digest=? WHERE request_id=?",
                      (result_id, canonical(body), body_digest, rid))
            event = {"channel_id": CHANNEL, "request_id": rid, "result_id": result_id}
            c.execute("INSERT INTO result_outbox VALUES (?,?,?,?)",
                      (rid, result_id, EVENT, canonical(event)))
            return self.receipt(self.row(c, rid))

    def result_get(self, args, grant):
        rid = identifier(exact(args, ["request_id"])["request_id"])
        with self.transaction(grant, "dot") as (c, now):
            row = self.row(c, rid)
            need(row["result_id"] is not None,
                 "expired" if now >= row["expires"] else "not_ready")
            return {**self.receipt(row), "result": json.loads(row["result"])}

    # Internal ONLY: not registered as MCP tools, and no outbound I/O.
    def claim_dispatch(self, request_id):
        rid = identifier(request_id)
        with self.transaction() as (c, now):
            row = self.row(c, rid)
            if now >= row["expires"] or row["result_id"] or row["dispatch_state"] != "ready":
                return False
            c.execute("UPDATE requests SET dispatch_state='unknown' WHERE request_id=?", (rid,))
            return True

    def observe_accepted(self, request_id):
        rid = identifier(request_id)
        with self.transaction() as (c, _):
            row = self.row(c, rid)
            need(row["dispatch_state"] in ("unknown", "accepted"), "not_claimed")
            c.execute("UPDATE requests SET dispatch_state='accepted' WHERE request_id=?", (rid,))

    def outbox_snapshot(self):
        """Internal fixture observer. Real delivery/claim/ack is not implemented."""
        with self.connect() as c:
            return [{"name": row["event_name"], "data": json.loads(row["event_data"])}
                    for row in c.execute("SELECT * FROM result_outbox ORDER BY request_id")]


def idschema():
    return {"type": "string", "pattern": "^" + UUID.pattern.replace(r"\Z", "$")}


def schema(properties):
    return {"type": "object", "properties": properties,
            "required": list(properties), "additionalProperties": False}


ID_ARGS = schema({"request_id": idschema()})
TOOL_SPECS = {
    "partner_request_create": ("dot", "create", "Register one synthetic ping.",
        schema({"request_id": idschema(), "partner": {"const": PARTNER},
                "kind": {"const": KIND}, "query": {"type": "string", "pattern": "^PING:[A-F0-9]{32}$"},
                "expires_at": {"type": "string", "format": "date-time"}})),
    "partner_request_status": ("dot", "request_status", "Observe exact request state.", ID_ARGS),
    "partner_result_get": ("dot", "result_get", "Read exact stored synthetic result.", ID_ARGS),
    "partner_request_get": ("bot", "request_get", "Read a known live synthetic ping.", ID_ARGS),
    "partner_result_submit": ("bot", "submit", "Store one correlated synthetic pong.",
        schema({"request_id": idschema(), "result_id": idschema(), "result": schema({
            "kind": {"const": KIND}, "input_digest": {"type": "string", "pattern": "^[a-f0-9]{64}$"},
            "response": {"type": "string", "pattern": "^PONG:[A-F0-9]{32}$"}})})),
}


def response(rid, result, modern=False):
    if modern:
        result = {**result, "resultType": "complete", "_meta": {META_SERVER: SERVER}}
    return 200, {"jsonrpc": "2.0", "id": rid, "result": result}


def rpc_error(rid, code, message, status=200, data=None):
    error = {"code": code, "message": message}
    if data is not None:
        error["data"] = data
    return status, {"jsonrpc": "2.0", "id": rid, "error": error}


def rpc(ledger, role, grant, req, headers):
    rid = None
    try:
        need(type(req) is dict and set(req) <= {"jsonrpc", "id", "method", "params"}
             and req.get("jsonrpc") == "2.0" and type(req.get("method")) is str,
             "invalid_request")
        if "id" in req:
            need(type(req["id"]) is int or
                 (type(req["id"]) is str and 1 <= len(req["id"]) <= 128), "invalid_request")
            rid = req["id"]
        method, params = req["method"], req.get("params", {})
        need(type(params) is dict, "invalid_params")
        meta = params.get("_meta", {})
        protocol = headers.get("mcp-protocol-version")
        modern = (method == "server/discover" or protocol not in (None, *LEGACY)
                  or "mcp-method" in headers or "mcp-name" in headers or
                  any(k.startswith("mcp-param-") for k in headers)
                  or (type(meta) is dict and (META_VERSION in meta or META_CAPABILITIES in meta)))
        if modern:
            need(type(meta) is dict and type(meta.get(META_CAPABILITIES)) is dict
                 and type(meta.get(META_VERSION)) is str, "invalid_meta")
            requested = meta[META_VERSION]
            if headers.get("mcp-protocol-version") != requested or headers.get("mcp-method") != method:
                return rpc_error(rid, -32020, "MCP header mismatch", 400)
            if not re.fullmatch(r"\d{4}-\d{2}-\d{2}", requested, re.ASCII):
                return rpc_error(rid, -32602, "Invalid protocol version", 400)
            if requested != VERSION:
                return rpc_error(rid, -32022, "Unsupported protocol version", 400,
                                 {"supported": [VERSION, *LEGACY], "requested": requested})
            if META_CLIENT in meta:
                client = meta[META_CLIENT]
                need(type(client) is dict and type(client.get("name")) is str
                     and type(client.get("version")) is str, "invalid_meta")
            if method == "tools/call":
                if headers.get("mcp-name") != params.get("name"):
                    return rpc_error(rid, -32020, "MCP header mismatch", 400)
            elif "mcp-name" in headers:
                return rpc_error(rid, -32020, "MCP header mismatch", 400)
            if any(k.startswith("mcp-param-") for k in headers):
                return rpc_error(rid, -32020, "Unexpected MCP parameter header", 400)
            params = {k: v for k, v in params.items() if k != "_meta"}
        else:
            # Deliberately sessionless: no session id is allocated or accepted.
            if "_meta" in params:
                need(type(meta) is dict, "invalid_params")
                params = {k: v for k, v in params.items() if k != "_meta"}
        capabilities = {"tools": {"listChanged": False}}
        if rid is None:
            if method == "notifications/initialized" and not modern and not params:
                return 202, None
            # Notifications never perform tool calls.
            return rpc_error(None, -32600, "Unsupported notification", 400)
        if method == "initialize" and not modern:
            exact(params, ["protocolVersion", "capabilities", "clientInfo"])
            client = params["clientInfo"]
            need(type(params["protocolVersion"]) is str and type(params["capabilities"]) is dict
                 and type(client) is dict and type(client.get("name")) is str
                 and type(client.get("version")) is str)
            version = params["protocolVersion"] if params["protocolVersion"] in LEGACY else LEGACY[0]
            return response(rid, {"protocolVersion": version, "capabilities": capabilities,
                                  "serverInfo": SERVER, "instructions": "Synthetic contract only."})
        if method == "server/discover" and modern:
            exact(params, [])
            return response(rid, {"supportedVersions": [VERSION, *LEGACY],
                "capabilities": capabilities, "instructions": "Synthetic contract only.",
                "ttlMs": 0, "cacheScope": "private"}, modern=True)
        if method == "ping":
            exact(params, [])
            return response(rid, {}, modern)
        if method == "tools/list":
            exact(params, [])
            items = [{"name": name, "description": spec[2], "inputSchema": spec[3]}
                     for name, spec in TOOL_SPECS.items() if spec[0] == role]
            return response(rid, {"tools": items, **({"ttlMs": 0, "cacheScope": "private"} if modern else {})}, modern)
        if method == "tools/call":
            exact(params, ["name", "arguments"])
            need(type(params["name"]) is str)
            spec = TOOL_SPECS.get(params["name"])
            if not spec:
                return rpc_error(rid, -32602, "Unknown tool")
            if spec[0] != role:
                return rpc_error(rid, -32602, "Forbidden tool", 403)
            try:
                value = getattr(ledger, spec[1])(params["arguments"], grant)
                return response(rid, {"content": [{"type": "text", "text": canonical(value)}],
                                      "structuredContent": value, "isError": False}, modern)
            except Rejected as e:
                if e.code == "grant_expired":
                    return rpc_error(rid, -32001, "Unauthorized", 401)
                return response(rid, {"content": [{"type": "text", "text": canonical({"error": e.code})}],
                                      "structuredContent": {"error": e.code}, "isError": True}, modern)
        return rpc_error(rid, -32601, "Method not found")
    except Rejected as e:
        return rpc_error(rid, -32600 if e.code == "invalid_request" else -32602,
                         "Invalid request" if e.code == "invalid_request" else "Invalid parameters", 400)
    except Exception:
        # No traceback, arbitrary request value or private file path to clients.
        return rpc_error(rid, -32603, "Internal error", 500)


class ProbeServer(ThreadingHTTPServer):
    """One role per listener. No configurable bind address or routing proxy."""
    daemon_threads = True
    allow_reuse_address = True

    def __init__(self, ledger, grants, role, port=0, *, enable_local_probe=False):
        need(enable_local_probe is True and role in ("dot", "bot"), "disabled")
        self.ledger, self.grants, self.role = ledger, grants, role
        super().__init__(("127.0.0.1", port), Handler)

    @property
    def local_host(self):
        return "127.0.0.1:" + str(self.server_port)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "PartnerProbe"
    sys_version = ""

    def setup(self):
        super().setup()
        self.connection.settimeout(3)

    def log_message(self, *_):
        pass

    def _send(self, status, body=None):
        raw = b"" if body is None else canonical(body).encode("ascii")
        try:
            self.send_response(status)
            self.send_header("Content-Length", str(len(raw)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("Connection", "close")
            self.send_header("X-Content-Type-Options", "nosniff")
            if status == 401:
                self.send_header("WWW-Authenticate", 'Bearer realm="partner-probe"')
            if status == 405:
                self.send_header("Allow", "POST")
            if body is not None:
                self.send_header("Content-Type", "application/json")
            self.end_headers()
            if self.command != "HEAD" and raw:
                self.wfile.write(raw)
        except (BrokenPipeError, ConnectionResetError, TimeoutError):
            pass
        self.close_connection = True

    def _single(self, name):
        values = self.headers.get_all(name, [])
        need(len(values) <= 1, "bad_header")
        return values[0] if values else None

    def _boundary(self):
        # Absolute-form URI, encoded aliases, alternate routes and query strings
        # are rejected by exact path comparison; Host/Origin prevent local DNS rebinding.
        need(self.path == "/mcp", "not_found")
        need(self._single("Host") == self.server.local_host, "forbidden")
        origin = self._single("Origin")
        need(origin is None or origin == "http://" + self.server.local_host, "forbidden")
        grant = self.server.grants.authenticate(self._single("Authorization"),
                                                self.server.role, self.server.ledger.clock())
        need(self._single("Mcp-Session-Id") is None, "bad_header")
        return grant

    def _reject(self, exc):
        status = {"unauthorized": 401, "grant_expired": 401, "forbidden": 403,
                  "not_found": 404, "too_large": 413, "bad_content": 415,
                  "bad_accept": 406}.get(exc.code, 400)
        self._send(status, {"error": exc.code})

    def do_POST(self):
        try:
            grant = self._boundary()
            need(self._single("Transfer-Encoding") is None and
                 self._single("Content-Encoding") is None, "bad_header")
            ctype = self._single("Content-Type") or ""
            need(ctype.lower() in ("application/json", "application/json; charset=utf-8"),
                 "bad_content")
            accept = (self._single("Accept") or "").lower()
            # JSON response mode; accept the normal MCP JSON+SSE offer.
            need(any(part.strip() == "application/json" for part in accept.split(",")), "bad_accept")
            length = self._single("Content-Length")
            need(type(length) is str and re.fullmatch(r"[0-9]{1,8}", length), "bad_header")
            size = int(length)
            need(0 < size <= MAX_BODY, "too_large")
            protocol_headers = {}
            for name in self.headers.keys():
                key = name.lower()
                if key.startswith("mcp-"):
                    protocol_headers[key] = self._single(name)
            raw = self.rfile.read(size)
            need(len(raw) == size, "invalid_json")
            req = load_json(raw)
            status, body = rpc(self.server.ledger, self.server.role, grant, req, protocol_headers)
            self._send(status, body)
        except Rejected as e:
            self._reject(e)
        except (TimeoutError, ConnectionResetError):
            self._send(400, {"error": "incomplete_request"})
        except Exception:
            self._send(500, {"error": "internal_error"})

    def _unsupported(self):
        try:
            self._boundary()
            self._send(405, {"error": "method_not_allowed"})
        except Rejected as e:
            self._reject(e)

    do_GET = do_HEAD = do_DELETE = do_PUT = do_PATCH = do_OPTIONS = do_TRACE = do_CONNECT = _unsupported

