"""M81 synthetic-only JSON MCP/HTTP API v2 pilot.

API Gateway verifies JWT signature; Lambda only trusts its authorizer context
and fences verified claims. No direct invokes, function URLs, source fetching,
conversations, or remote event dispatch. MCP revision 2025-11-25 JSON only.
"""
from __future__ import annotations
import base64
import binascii
import datetime as dt
import hashlib
import json
import os
import re
import time
import uuid
from dataclasses import dataclass

MAX_BODY = 128 * 1024
MAX_DEPTH = 16
MAX_ELEMENTS = 4096
MAX_SAFE = (1 << 53) - 1
LEGACY_VERSION = "2025-11-25"
ROLES = ("publisher", "analyst")
TOOL_NAMES = {
    "publisher": ("publish_news_issue",),
    "analyst": ("list_pending_news", "claim_news_issue", "commit_news_issue"),
}
STAMP = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\Z", re.ASCII)
FEED = re.compile(r"m81-synthetic(?:-[a-z0-9-]+)?\Z")
SOURCE = re.compile(r"https://example\.invalid/[a-zA-Z0-9][a-zA-Z0-9_./-]{0,191}\Z")
HASH = re.compile(r"[0-9a-f]{64}\Z")
SYNTHETIC_SUMMARIES = {
    "report": ("synthetic:important", "synthetic:correction"),
    "skip": ("synthetic:duplicate", "synthetic:unverified", "synthetic:unavailable", "synthetic:no-news"),
}


class Invalid(ValueError):
    """Untrusted input does not conform to the restricted contract."""


def _fail():
    raise Invalid("Invalid input")


def _integer(raw):
    if len(raw) > 17:
        _fail()
    value = int(raw)
    if abs(value) > MAX_SAFE:
        _fail()
    return value


def _pairs(items):
    obj = {}
    for key, value in items:
        if key in obj:
            _fail()
        obj[key] = value
    return obj


def _validate_tree(root):
    nodes = 0
    stack = [(root, 0)]
    while stack:
        value, depth = stack.pop()
        nodes += 1
        if depth > MAX_DEPTH or nodes > MAX_ELEMENTS:
            _fail()
        if isinstance(value, dict):
            for key, val in value.items():
                if not isinstance(key, str):
                    _fail()
                stack.extend([(key, depth + 1), (val, depth + 1)])
        elif isinstance(value, list):
            stack.extend((val, depth + 1) for val in value)
        elif isinstance(value, str):
            try:
                value.encode("utf-8", errors="strict")
            except UnicodeError as exc:
                raise Invalid("Invalid Unicode") from exc
        elif type(value) is int:
            if abs(value) > MAX_SAFE:
                _fail()
        elif value is not None and type(value) is not bool:
            _fail()
    return root


def parse_json(raw: bytes):
    """Only UTF-8 and safe integers; no duplicates/floats, bounded size/depth."""
    if not isinstance(raw, bytes) or len(raw) > MAX_BODY:
        _fail()
    try:
        source = raw.decode("utf-8", errors="strict")
        depth = 0
        quoted = escaped = False
        for char in source:
            if quoted:
                if escaped:
                    escaped = False
                elif char == "\\":
                    escaped = True
                elif char == '"':
                    quoted = False
            elif char == '"':
                quoted = True
            elif char in "[{":
                depth += 1
                if depth > MAX_DEPTH:
                    _fail()
            elif char in "]}":
                depth -= 1
        return _validate_tree(json.loads(source, object_pairs_hook=_pairs,
                                         parse_int=_integer, parse_float=lambda _: _fail(),
                                         parse_constant=lambda _: _fail()))
    except (ValueError, UnicodeError, RecursionError) as exc:
        raise Invalid("Invalid JSON") from exc


def canonical_bytes(value):
    """RFC 8785 JCS integer/string subset; deliberately rejects floats."""
    _validate_tree(value)
    def canon(item):
        if isinstance(item, dict):
            keys = sorted(item, key=lambda key: key.encode("utf-16-be"))
            return "{" + ",".join(canon(key) + ":" + canon(item[key]) for key in keys) + "}"
        if isinstance(item, list):
            return "[" + ",".join(map(canon, item)) + "]"
        return json.dumps(item, ensure_ascii=False, allow_nan=False, separators=(",", ":"))
    return canon(value).encode("utf-8")


def digest(value):
    return hashlib.sha256(canonical_bytes(value)).hexdigest()


def _exact(obj, keys):
    if type(obj) is not dict or set(obj) != set(keys):
        _fail()


def _uuid(value):
    if type(value) is not str or len(value) != 36:
        _fail()
    try:
        parsed = uuid.UUID(value)
    except (ValueError, AttributeError) as exc:
        raise Invalid("Invalid identifier") from exc
    if str(parsed) != value or not parsed.int:
        _fail()
    return value


def _stamp(value):
    if type(value) is not str or not STAMP.fullmatch(value):
        _fail()
    try:
        return int(dt.datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ")
                   .replace(tzinfo=dt.timezone.utc).timestamp())
    except (ValueError, OverflowError, OSError) as exc:
        raise Invalid("Invalid UTC timestamp") from exc


def _text(value, maximum):
    if type(value) is not str or len(value) > maximum or not value.strip():
        _fail()
    return value


def validate_edition(edition, config, now):
    _exact(edition, ("schema_version", "edition_id", "edition_kind", "issued_at",
                    "coverage_start", "coverage_end", "articles", "sources", "correction_of"))
    if type(edition["schema_version"]) is not int or edition["schema_version"] != 1:
        _fail()
    identifier = _uuid(edition["edition_id"])
    kind = edition["edition_kind"]
    if kind not in ("regular", "extra", "correction"):
        _fail()
    correction = edition["correction_of"]
    if kind == "correction":
        if _uuid(correction) == identifier:
            _fail()
    elif correction is not None:
        _fail()
    first, last, issued = (_stamp(edition[key]) for key in
                            ("coverage_start", "coverage_end", "issued_at"))
    if not config.start <= first <= last <= issued <= now < config.end:
        _fail()
    sources, articles = edition["sources"], edition["articles"]
    if type(sources) is not list or len(sources) != 1:
        _fail()
    source = sources[0]
    _exact(source, ("source_kind", "status"))
    if source["source_kind"] != "synthetic" or source["status"] not in (
            "fetched", "no_results", "unavailable"):
        _fail()
    if type(articles) is not list or len(articles) > 20:
        _fail()
    if bool(articles) != (source["status"] == "fetched"):
        _fail()
    seen = set()
    for article in articles:
        _exact(article, ("article_id", "headline", "summary", "source_kind",
                         "source_url", "source_at"))
        aid = _uuid(article["article_id"])
        if aid in seen or article["source_kind"] != "synthetic":
            _fail()
        seen.add(aid)
        _text(article["headline"], 200)
        _text(article["summary"], 2000)
        url = article["source_url"]
        if type(url) is not str or not SOURCE.fullmatch(url):
            _fail()
        if not first <= _stamp(article["source_at"]) <= last:
            _fail()
    return edition


def validate_result(result, production=False):
    _exact(result, ("outcome", "summary"))
    if result["outcome"] not in ("report", "skip"):
        _fail()
    _text(result["summary"], 4000)
    if production and result["summary"] not in SYNTHETIC_SUMMARIES[result["outcome"]]:
        _fail()
    return result


@dataclass(frozen=True)
class Config:
    role: str
    feed: str
    start: int
    end: int
    issuer: str
    audience: str
    subject: str
    scope: str
    # None is strictly an in-process test fixture, never from_environment.
    allowed_digests: tuple[str, ...] | None = None

    def valid(self):
        if (self.role not in ROLES or not isinstance(self.feed, str)
                or len(self.feed) > 64 or not FEED.fullmatch(self.feed)
                or type(self.start) is not int or type(self.end) is not int
                or not 0 < self.start < self.end <= MAX_SAFE
                or self.end - self.start > 7 * 86400):
            return False
        if self.allowed_digests is not None:
            vals = self.allowed_digests
            if (type(vals) is not tuple or not 1 <= len(vals) <= 16
                    or any(type(v) is not str or not HASH.fullmatch(v) for v in vals)
                    or len(set(vals)) != len(vals)):
                return False
        return (all(type(v) is str and bool(v.strip()) and len(v) <= 512 for v in
                    (self.issuer, self.audience, self.subject, self.scope))
                and self.issuer.startswith("https://") and not any(c.isspace() for c in self.scope))

    @classmethod
    def from_environment(cls):
        cfg = cls(os.environ["PILOT_ROLE"], os.environ["PILOT_FEED"],
                  int(os.environ["PILOT_START_EPOCH"]), int(os.environ["PILOT_END_EPOCH"]),
                  os.environ["JWT_ISSUER"], os.environ["JWT_AUDIENCE"],
                  os.environ["JWT_SUBJECT"], os.environ["JWT_SCOPE"],
                  tuple(os.environ["PILOT_ALLOWED_DIGESTS"].split(",")))
        if not cfg.valid():
            raise Invalid("Invalid configuration")
        return cfg


def _epoch(value):
    if type(value) is int and 0 <= value <= MAX_SAFE:
        return value
    if type(value) is str and re.fullmatch(r"(?:0|[1-9][0-9]{0,15})", value):
        parsed = int(value)
        if parsed <= MAX_SAFE:
            return parsed
    _fail()


def _authorized(event, cfg, now):
    try:
        if event["version"] != "2.0":
            return False
        jwt = event["requestContext"]["authorizer"]["jwt"]
        claims, scope_set = jwt["claims"], jwt["scopes"]
        if type(claims) is not dict or type(scope_set) is not list:
            return False
        aud = claims["aud"]
        if (claims["iss"] != cfg.issuer or claims["sub"] != cfg.subject
                or not (aud == cfg.audience or aud == [cfg.audience])
                or cfg.scope not in scope_set or _epoch(claims["exp"]) <= now):
            return False
        for name in ("nbf", "iat"):
            if name in claims and _epoch(claims[name]) > now:
                return False
        claimed_scope = claims.get("scope", claims.get("scp"))
        if type(claimed_scope) is str:
            claimed_scope = claimed_scope.split()
        return (type(claimed_scope) is list and cfg.scope in claimed_scope
                and all(type(s) is str for s in claimed_scope)
                and all(type(s) is str for s in scope_set))
    except (KeyError, TypeError, Invalid):
        return False


def _headers(event):
    raw = event.get("headers")
    if not isinstance(raw, dict):
        _fail()
    result = {}
    for name, val in raw.items():
        if type(name) is not str or type(val) is not str or name.lower() in result:
            _fail()
        result[name.lower()] = val
    return result


def _read_body(event):
    body = event.get("body")
    if type(body) is not str:
        _fail()
    if event.get("isBase64Encoded") is True:
        if len(body) > ((MAX_BODY + 2) // 3) * 4:
            _fail()
        try:
            raw = base64.b64decode(body, validate=True)
        except (ValueError, binascii.Error) as exc:
            raise Invalid("Invalid body") from exc
    elif event.get("isBase64Encoded") is False or event.get("isBase64Encoded") is None:
        try:
            raw = body.encode("utf-8", errors="strict")
        except UnicodeError as exc:
            raise Invalid("Invalid body") from exc
    else:
        _fail()
    return parse_json(raw)


def _response(status, payload=None):
    return {"statusCode": status,
            "headers": {"content-type": "application/json; charset=utf-8",
                        "cache-control": "no-store", "x-content-type-options": "nosniff"},
            "body": "" if payload is None else json.dumps(payload, ensure_ascii=True, allow_nan=False,
                                                           separators=(",", ":"))}


def _rpc_error(status, code, message, request_id=None):
    return _response(status, {"jsonrpc": "2.0", "id": request_id,
                              "error": {"code": code, "message": message}})


def _rpc_result(request_id, result):
    return _response(200, {"jsonrpc": "2.0", "id": request_id, "result": result})


def _tool_result(request_id, data, error=False):
    if type(data) is not dict:
        raise Invalid("Invalid ledger receipt")
    return _rpc_result(request_id, {"content": [{"type": "text", "text": json.dumps(
        data, ensure_ascii=True, allow_nan=False, separators=(",", ":"))}],
                                    "structuredContent": data, "isError": error})


def _obj(properties):
    return {"type": "object", "properties": properties, "required": list(properties),
            "additionalProperties": False}


def _str(maximum):
    return {"type": "string", "minLength": 1, "maxLength": maximum}


def _enum(*values):
    return {"type": "string", "enum": list(values)}


UUID_SCHEMA = {"type": "string", "format": "uuid", "minLength": 36, "maxLength": 36}
STAMP_SCHEMA = {"type": "string", "format": "date-time", "minLength": 20, "maxLength": 20}
ARTICLE_SCHEMA = _obj({
    "article_id": UUID_SCHEMA, "headline": _str(200), "summary": _str(2000),
    "source_kind": _enum("synthetic"),
    "source_url": {"type": "string", "pattern": r"^https://example\.invalid/[a-zA-Z0-9][a-zA-Z0-9_./-]{0,191}$"},
    "source_at": STAMP_SCHEMA,
})
EDITION_SCHEMA = _obj({
    "schema_version": {"type": "integer", "const": 1},
    "edition_id": UUID_SCHEMA, "edition_kind": _enum("regular", "extra", "correction"),
    "issued_at": STAMP_SCHEMA, "coverage_start": STAMP_SCHEMA, "coverage_end": STAMP_SCHEMA,
    "articles": {"type": "array", "maxItems": 20, "items": ARTICLE_SCHEMA},
    "sources": {"type": "array", "minItems": 1, "maxItems": 1, "items":
                _obj({"source_kind": _enum("synthetic"),
                      "status": _enum("fetched", "no_results", "unavailable")})},
    "correction_of": {"anyOf": [UUID_SCHEMA, {"type": "null"}]},
})
CLAIM_SCHEMA = {"edition_id": UUID_SCHEMA, "claim_id": UUID_SCHEMA}
RESULT_SCHEMA = _obj({"outcome": _enum("report", "skip"), "summary": _str(4000)})
PROD_RESULT_SCHEMA = {"oneOf": [
    _obj({"outcome": _enum(outcome), "summary": _enum(*summaries)})
    for outcome, summaries in SYNTHETIC_SUMMARIES.items()]}


def _tool(name, desc, args, read_only=False):
    return {"name": name, "description": desc, "inputSchema": args,
            "annotations": {"readOnlyHint": read_only, "destructiveHint": False,
                            "idempotentHint": True, "openWorldHint": False}}


TOOLS = {
    "publish_news_issue": _tool("publish_news_issue", "Store one FICTIONAL test edition only. Do not submit real news or personal information.",
                                 EDITION_SCHEMA),
    "list_pending_news": _tool("list_pending_news", "List synthetic edition IDs with work still pending.", _obj({}), True),
    "claim_news_issue": _tool("claim_news_issue", "Claim a synthetic edition with a stable random UUID.",
                              _obj(CLAIM_SCHEMA)),
    "commit_news_issue": _tool("commit_news_issue", "Commit only a proposed synthetic result to the ledger. Does not deliver any real message.",
                               _obj({**CLAIM_SCHEMA, "result": RESULT_SCHEMA})),
}


def _tool_list(cfg):
    tools = []
    for name in TOOL_NAMES[cfg.role]:
        tool = TOOLS[name]
        if cfg.allowed_digests is not None and name == "commit_news_issue":
            tool = {**tool, "inputSchema": _obj({**CLAIM_SCHEMA, "result": PROD_RESULT_SCHEMA})}
        tools.append(tool)
    return tools


def _tool_call(ledger, config, request_id, params, now):
    if type(params) is not dict or not {"name"} <= set(params) <= {"name", "arguments", "_meta"}:
        return _rpc_error(200, -32602, "Invalid params", request_id)
    name, args = params["name"], params.get("arguments", {})
    if type(name) is not str or name not in TOOL_NAMES[config.role]:
        return _rpc_error(200, -32602, "Unknown tool for this role", request_id)
    try:
        if name == "publish_news_issue":
            args = validate_edition(args, config, now)
            edition_digest = digest(args)
            if config.allowed_digests is not None and edition_digest not in config.allowed_digests:
                return _tool_result(request_id, {"status": "error", "code": "unregistered_fixture"}, True)
            data = ledger.publish(args, edition_digest, now)
        elif name == "list_pending_news":
            _exact(args, ())
            data = ledger.pending(now)
        elif name == "claim_news_issue":
            _exact(args, CLAIM_SCHEMA)
            data = ledger.claim(_uuid(args["edition_id"]), _uuid(args["claim_id"]), now)
        else:
            _exact(args, (*CLAIM_SCHEMA, "result"))
            result = validate_result(args["result"], config.allowed_digests is not None)
            data = ledger.commit(_uuid(args["edition_id"]), _uuid(args["claim_id"]),
                                 result, digest(result), now)
        return _tool_result(request_id, data)
    except Invalid:
        return _rpc_error(200, -32602, "Invalid synthetic input", request_id)
    except Exception as exc:
        try:
            from ledger import LedgerError
        except ImportError:
            return _rpc_error(500, -32603, "Operation failed")
        if isinstance(exc, LedgerError):
            code = getattr(exc, "code", "")
            if type(code) is not str or not re.fullmatch(r"[a-z][a-z0-9_-]{0,39}", code):
                code = "ledger_error"
            return _tool_result(request_id, {"status": "error", "code": code}, True)
        return _rpc_error(500, -32603, "Operation failed")


def dispatch(event, ledger, config: Config, now: int):
    if not config.valid() or type(now) is not int:
        return _response(503, {"error": "configuration_unavailable"})
    if not config.start <= now < config.end:
        return _response(403, {"error": "pilot_closed"})
    if not _authorized(event, config, now):
        return _response(403, {"error": "forbidden"})
    try:
        method = event["requestContext"]["http"]["method"]
        if event["routeKey"] != method + " /mcp/" + config.role:
            return _response(403, {"error": "forbidden"})
        headers = _headers(event)
        if "origin" in headers:
            return _response(403, {"error": "origin_not_allowed"})
        if method != "POST":
            result = _response(405, {"error": "method_not_allowed"})
            result["headers"]["allow"] = "POST"
            return result
        if headers.get("content-type", "").split(";", 1)[0].strip().lower() != "application/json":
            return _response(415, {"error": "application_json_required"})
        acceptable = {part.split(";", 1)[0].strip().lower() for part in
                      headers.get("accept", "").split(",")}
        if not {"application/json", "text/event-stream"} <= acceptable:
            return _response(406, {"error": "accept_json_and_sse_required"})
        if headers.get("mcp-protocol-version") not in (None, LEGACY_VERSION):
            return _response(400, {"error": "unsupported_protocol_version"})
        req = _read_body(event)
    except (KeyError, TypeError, Invalid):
        return _rpc_error(400, -32700, "Invalid request body")
    if type(req) is not dict or req.get("jsonrpc") != "2.0":
        return _rpc_error(400, -32600, "Invalid request")
    if not set(req) <= {"jsonrpc", "id", "method", "params"}:
        return _rpc_error(400, -32600, "Invalid request")
    method = req.get("method")
    request_id = req.get("id")
    if type(method) is not str or ("id" in req and type(request_id) not in (str, int)):
        return _rpc_error(400, -32600, "Invalid request")
    params = req.get("params", {})
    if type(params) is not dict:
        return _rpc_error(400, -32602, "Invalid params", request_id)
    if "id" not in req:
        if method == "notifications/initialized":
            return _response(202)
        return _rpc_error(400, -32600, "Unsupported notification")
    if method == "initialize":
        if (type(params.get("protocolVersion")) is not str
                or type(params.get("capabilities")) is not dict or type(params.get("clientInfo")) is not dict):
            return _rpc_error(200, -32602, "Invalid initialize params", request_id)
        return _rpc_result(request_id, {"protocolVersion": LEGACY_VERSION,
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": "m81-synthetic-pilot", "version": "0.1.0"},
            "instructions": "Synthetic test data only. No real news, messages, or event delivery."})
    if method == "ping":
        return _rpc_result(request_id, {})
    if method == "tools/list":
        if not set(params) <= {"_meta"}:
            return _rpc_error(200, -32602, "Invalid list params", request_id)
        return _rpc_result(request_id, {"tools": _tool_list(config)})
    if method == "tools/call":
        return _tool_call(ledger, config, request_id, params, now)
    return _rpc_error(400, -32601, "Method not found", request_id)


def handler(event, context):
    try:
        config = Config.from_environment()
        class Lazy:
            def __getattr__(self, name):
                from ledger import Ledger
                return getattr(Ledger.from_environment(), name)
        return dispatch(event, Lazy(), config, int(time.time()))
    except Exception:
        return _response(503, {"error": "pilot_unavailable"})
