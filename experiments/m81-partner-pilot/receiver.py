"""M81 phase-one synthetic partner MCP. Separate from newspaper and SSP.
API Gateway JWT signature verification is obligatory; this handler fences claims.
No direct Lambda invoke grant to clients. Public route serves metadata only.
"""
from __future__ import annotations
import base64
import binascii
import json
import os
import re
import time
import uuid
from dataclasses import dataclass
from urllib.parse import urlsplit
from ledger import LedgerError, request_digest, result_digest
from webhook import WebhookDispatcher

MAX_BODY = 16 * 1024
MAX_DEPTH = 12
MAX_ELEMENTS = 1024
MAX_SAFE = (1 << 53) - 1
LEGACY_VERSION = "2025-11-25"
MODERN_VERSION = "2026-07-28"
SUPPORTED_VERSIONS = (MODERN_VERSION, LEGACY_VERSION)
META_VERSION = "io.modelcontextprotocol/protocolVersion"
META_CAPABILITIES = "io.modelcontextprotocol/clientCapabilities"
META_CLIENT = "io.modelcontextprotocol/clientInfo"
META_SERVER = "io.modelcontextprotocol/serverInfo"
SERVER_INFO = {"name": "assistant-bridge", "version": "0.1.0"}
INSTRUCTIONS = "Exactly one synthetic ping/pong only. Never send real text. An unknown dispatch may be observed but must not be resent."
ROLES = ("dot", "bot")
CAPS = {"tools": {"listChanged": False}}
HASH = re.compile(r"[0-9a-f]{64}\Z")
FEED = re.compile(r"assistant-bridge-p1-[a-z0-9-]{1,32}\Z")
class Invalid(ValueError):
    pass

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



@dataclass(frozen=True)
class Config:
    role: str
    feed: str
    issuer: str
    audience: str
    subject: str
    scope: str
    expires_at: int
    resource_url: str
    starts_at: int
    dispatch_enabled: bool

    @classmethod
    def from_environment(cls):
        return cls(os.environ["ROLE"], os.environ["FEED_ID"],
                   os.environ["JWT_ISSUER"], os.environ["JWT_AUDIENCE"],
                   os.environ["JWT_SUBJECT"], os.environ["JWT_SCOPE"],
                   _epoch(os.environ["PILOT_EXPIRES_AT"]), os.environ["RESOURCE_URL"],
                   _epoch(os.environ["PILOT_START_EPOCH"]),
                   {"NO":False,"YES":True}[os.environ["PILOT_DISPATCH_ENABLED"]])

    def valid(self):
        try:
            if self.role not in ROLES or not FEED.fullmatch(self.feed):
                return False
            if not all(type(v) is str and 0 < len(v) <= 1024 and
                       not any(ord(c)<33 or ord(c)>126 for c in v)
                       for v in (self.issuer,self.audience,self.subject,self.scope,self.resource_url)):
                return False
            issuer, resource = urlsplit(self.issuer), urlsplit(self.resource_url)
            return (issuer.scheme == resource.scheme == "https" and issuer.hostname and resource.hostname
                    and not issuer.username and not resource.username and not issuer.password and not resource.password
                    and not issuer.query and not resource.query and not issuer.fragment and not resource.fragment
                    and issuer.port in (None,443) and resource.port in (None,443)
                    and resource.path == "/mcp/" + self.role and type(self.expires_at) is int
                    and type(self.starts_at) is int and type(self.dispatch_enabled) is bool
                    and 0 < self.starts_at < self.expires_at <= MAX_SAFE
                    and self.expires_at-self.starts_at <= 7*86400)
        except (TypeError, ValueError):
            return False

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


def _rpc_error(status, code, message, request_id=None, data=None):
    err = {"code": code, "message": message}
    if data is not None:
        err["data"] = data
    return _response(status, {"jsonrpc": "2.0", "id": request_id, "error": err})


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



UUID_SCHEMA = {"type":"string","format":"uuid","minLength":36,"maxLength":36}
HASH_SCHEMA = {"type":"string","pattern":"^[0-9a-f]{64}$"}
ID = {"request_id": UUID_SCHEMA}
CREATE = {**ID, "expires_at":{"type":"integer","minimum":1,"maximum":MAX_SAFE}}
SUBMIT = {**ID, "request_digest":HASH_SCHEMA,"result_digest":HASH_SCHEMA}
def _tool(name, description, args, read_only):
    return {"name":name,"description":description,"inputSchema":_obj(args),
            "annotations":{"readOnlyHint":read_only,"destructiveHint":False,
                           "idempotentHint":True,"openWorldHint":not read_only and name=="partner_request_create"}}
TOOLS = {
    "partner_request_create":_tool("partner_request_create", "Create one synthetic ping and claim one outbound Webhook attempt. expiry epoch seconds, at most 30 minutes. Unknown is observe-only; never create another ID.", CREATE, False),
    "partner_request_status":_tool("partner_request_status","Inspect one synthetic request; never dispatch.", ID, True),
    "partner_result_get":_tool("partner_result_get","Read one correlated synthetic pong; no external send.", ID, True),
    "partner_request_get":_tool("partner_request_get","Read one synthetic ping by received UUID; The stored request_digest and expected_result_digest are supplied for the exact fixed pong. Copy both values, do not invent hashes.", ID, True),
    "partner_result_submit":_tool("partner_result_submit","Store one synthetic pong. Supply exact ID, stored request_digest, and expected_result_digest from get as result_digest. Never supply free text.", SUBMIT, False),
}
TOOL_NAMES = {"dot":("partner_request_create","partner_request_status","partner_result_get"),
              "bot":("partner_request_get","partner_result_submit")}

def _tool_call(ledger, cfg, request_id, params, now, webhook, token_expiry):
    try:
        clean = {k:v for k,v in params.items() if k!="_meta"}
        _exact(clean, ("name","arguments"))
        name, args = clean["name"], clean["arguments"]
        if type(name) is not str or name not in TOOL_NAMES[cfg.role]:
            return _tool_result(request_id, {"error":"forbidden_tool"}, True)
        if name == "partner_request_create":
            if not cfg.dispatch_enabled:
                return _tool_result(request_id, {"error":"dispatch_disabled"}, True)
            _exact(args, CREATE); rid = _uuid(args["request_id"]); expiry = args["expires_at"]
            if type(expiry) is not int or not now < expiry <= min(now+1800,cfg.expires_at):
                _fail()
            req = ledger.create(rid, request_digest(rid,expiry),expiry)
            # A conditional durable claim is made before any external action.
            # No second claim/POST on receipt loss, restart, timeout or status poll.
            if req.get("dispatch_claimed") is True:
                try:
                    outcome = webhook.invoke(rid,expiry,min(token_expiry,cfg.expires_at))
                except Exception:
                    outcome = "unknown"
                if outcome == "accepted":
                    ledger.record_dispatch(rid, "accepted")
                req = ledger.status(rid)
            return _tool_result(request_id, req)
        if name == "partner_result_submit":
            _exact(args, SUBMIT); rid = _uuid(args["request_id"])
            for key in ("request_digest","result_digest"):
                if type(args[key]) is not str or not HASH.fullmatch(args[key]):
                    _fail()
            if result_digest(rid,args["request_digest"]) != args["result_digest"]:
                _fail()
            return _tool_result(request_id,ledger.submit(rid,args["request_digest"],args["result_digest"]))
        _exact(args, ID); rid = _uuid(args["request_id"])
        if name == "partner_request_status":
            return _tool_result(request_id,ledger.status(rid))
        if name == "partner_request_get":
            req = ledger.get(rid)
            return _tool_result(request_id,{**req,"expected_result_digest":result_digest(rid,req["request_digest"])})
        result = ledger.result_get(rid)
        return _tool_result(request_id,result if result is not None else {"request_id":rid,"status":"pending"})
    except Invalid:
        return _tool_result(request_id,{"error":"invalid_input"},True)
    except LedgerError as exc:
        code = exc.code if exc.code in ("invalid_input","not_found","expired","conflict","unavailable") else "unavailable"
        return _tool_result(request_id,{"error":code},True)
    except Exception:
        return _tool_result(request_id,{"error":"unavailable"},True)

def _modern_response(response):
    """Decorate our own RPC output, preserving business receipts and failures."""
    payload = json.loads(response["body"])
    if "result" in payload:
        payload["result"] = {**payload["result"], "resultType": "complete",
                             "_meta": {META_SERVER: SERVER_INFO}}
    elif payload.get("error", {}).get("code") == -32602:
        response["statusCode"] = 400
    response["body"] = json.dumps(payload, ensure_ascii=True, allow_nan=False, separators=(",", ":"))
    return response


def _modern_attempt(headers, method, params):
    """Modern-shaped requests cannot silently fall back to legacy."""
    meta = params.get("_meta") if type(params) is dict else None
    return (headers.get("mcp-protocol-version") not in (None, LEGACY_VERSION)
            or "mcp-method" in headers or "mcp-name" in headers
            or any(k.startswith("mcp-param-") for k in headers)
            or method == "server/discover"
            or (type(meta) is dict and (META_VERSION in meta or META_CAPABILITIES in meta)))


def _resolve_name_header(value):
    if type(value) is not str:
        _fail()
    if value.startswith("=?base64?") and value.endswith("?="):
        try:
            return base64.b64decode(value[9:-2], validate=True).decode("utf-8", "strict")
        except (UnicodeError, binascii.Error, ValueError) as exc:
            raise Invalid("Invalid name header") from exc
    if not value or value != value.strip() or any(not (32 <= ord(c) <= 126 or c == "\t") for c in value):
        _fail()
    return value


def _validate_modern(headers, method, params, request_id):
    """Official 2026-07-28: metadata and mirrored headers, before work."""
    meta = params.get("_meta")
    if (type(meta) is not dict or type(meta.get(META_VERSION)) is not str
            or type(meta.get(META_CAPABILITIES)) is not dict):
        return _rpc_error(400, -32602, "Required request metadata is missing or invalid", request_id)
    version = meta[META_VERSION]
    if not re.fullmatch(r"\d{4}-\d{2}-\d{2}", version, re.ASCII):
        return _rpc_error(400, -32602, "Invalid protocol version", request_id)
    client = meta.get(META_CLIENT)
    if META_CLIENT in meta and (type(client) is not dict
            or type(client.get("name")) is not str or type(client.get("version")) is not str):
        return _rpc_error(400, -32602, "Invalid client metadata", request_id)
    if headers.get("mcp-protocol-version") != version or headers.get("mcp-method") != method:
        return _rpc_error(400, -32020, "Required MCP header missing or mismatched", request_id)
    if version != MODERN_VERSION:
        return _rpc_error(400, -32022, "Unsupported protocol version", request_id,
                          {"supported": list(SUPPORTED_VERSIONS), "requested": version})
    named = {"tools/call": "name", "resources/read": "uri", "prompts/get": "name"}
    try:
        if method in named:
            if (type(params.get(named[method])) is not str
                    or _resolve_name_header(headers.get("mcp-name")) != params[named[method]]):
                _fail()
        elif "mcp-name" in headers:
            _fail()
        # No x-mcp-header declared; never trust unverified mirrors.
        if any(k.startswith("mcp-param-") for k in headers):
            _fail()
    except Invalid:
        return _rpc_error(400, -32020, "MCP name or parameter header mismatched", request_id)
    return None



def dispatch(event, ledger, config: Config, now: int, webhook=None):
    if not config.valid() or type(now) is not int:
        return _response(503, {"error": "configuration_unavailable"})
    if not config.starts_at <= now < config.expires_at:
        return _response(403, {"error":"pilot_closed"})
    try:
        if event.get("version") != "2.0":
            return _response(403,{"error":"forbidden"})
        method = event["requestContext"]["http"]["method"]
        route = event["routeKey"]
        metadata_path = "/.well-known/oauth-protected-resource/mcp/" + config.role
        data_path = "/mcp/" + config.role
        # Metadata is public only on its exact GET path: no secret, no DB/dispatch.
        if method == "GET" and route == "GET " + metadata_path and event.get("rawPath") == metadata_path:
            return _response(200, {"resource":config.resource_url,
                "authorization_servers":[config.issuer], "scopes_supported":[config.scope],
                "bearer_methods_supported":["header"]})
        if route != method+" "+data_path or event.get("rawPath") != data_path:
            return _response(403,{"error":"forbidden"})
        if not _authorized(event,config,now):
            # JWT gateway may reject first; official client's fallback discovery needs real test.
            resource_meta = config.resource_url.replace(data_path,metadata_path)
            result = _response(401,{"error":"unauthorized"})
            result["headers"]["www-authenticate"] = 'Bearer resource_metadata="'+resource_meta+'"'
            return result
        token_expiry = _epoch(event["requestContext"]["authorizer"]["jwt"]["claims"]["exp"])
        headers = _headers(event)
        if "origin" in headers:
            return _response(403,{"error":"origin_not_allowed"})
        if method != "POST":
            result = _response(405,{"error":"method_not_allowed"}); result["headers"]["allow"]="POST"; return result
        if headers.get("content-type","").split(";",1)[0].strip().lower() != "application/json":
            return _response(415,{"error":"application_json_required"})
        acceptable = {p.split(";",1)[0].strip().lower() for p in headers.get("accept","").split(",")}
        if not {"application/json","text/event-stream"} <= acceptable:
            return _response(406,{"error":"accept_json_and_sse_required"})
        req = _read_body(event)
    except (KeyError,TypeError,Invalid):
        return _rpc_error(400,-32700,"Invalid request body")
    if type(req) is not dict or req.get("jsonrpc") != "2.0" or not set(req)<={"jsonrpc","id","method","params"}:
        return _rpc_error(400,-32600,"Invalid request")
    method, rid, params = req.get("method"), req.get("id"), req.get("params",{})
    if type(method) is not str or ("id" in req and type(rid) not in (str,int)):
        return _rpc_error(400,-32600,"Invalid request")
    if type(params) is not dict:
        return _rpc_error(400,-32602,"Invalid params",rid)
    modern = _modern_attempt(headers,method,params)
    if modern:
        if "id" not in req:
            return _rpc_error(400,-32600,"Unsupported notification")
        invalid = _validate_modern(headers,method,params,rid)
        if invalid is not None:
            return invalid
    elif "id" not in req:
        if method=="notifications/initialized":
            return _response(202)
        return _rpc_error(400,-32600,"Unsupported notification")
    if method=="initialize" and not modern:
        if (type(params.get("protocolVersion")) is not str or
            type(params.get("capabilities")) is not dict or type(params.get("clientInfo")) is not dict):
            return _rpc_error(200,-32602,"Invalid initialize params",rid)
        return _rpc_result(rid,{"protocolVersion":LEGACY_VERSION,"capabilities":CAPS,
                                "serverInfo":SERVER_INFO,"instructions":INSTRUCTIONS})
    if method=="server/discover" and modern:
        if set(params)!={"_meta"}:
            return _rpc_error(400,-32602,"Invalid discover params",rid)
        return _modern_response(_rpc_result(rid,{"supportedVersions":list(SUPPORTED_VERSIONS),"capabilities":CAPS,
                                                 "instructions":INSTRUCTIONS,"ttlMs":0,"cacheScope":"private"}))
    if method=="ping" and not modern:
        return _rpc_result(rid,{})
    if method=="tools/list":
        if not set(params)<={"_meta"}:
            return _rpc_error(400 if modern else 200,-32602,"Invalid list params",rid)
        result={"tools":[TOOLS[n] for n in TOOL_NAMES[config.role]]}
        if modern:
            result.update({"ttlMs":0,"cacheScope":"private"})
        response=_rpc_result(rid,result)
    elif method=="tools/call":
        response=_tool_call(ledger,config,rid,params,now,webhook,token_expiry)
    else:
        response=_rpc_error(404 if modern else 400,-32601,"Method not found",rid)
    # _modern_response expects a result or JSON RPC error; no stream response.
    return _modern_response(response) if modern else response

def handler(event, context):
    try:
        cfg=Config.from_environment()
        class Lazy:
            instance=None
            def __getattr__(self,name):
                if self.instance is None:
                    import boto3
                    from ledger import Ledger
                    self.instance=Ledger(boto3.client("dynamodb"),os.environ["TABLE_NAME"],cfg.feed)
                return getattr(self.instance,name)
        class LazyWebhook:
            def invoke(self,rid,expiry,auth_expiry):
                if cfg.role!="dot":
                    return "unknown"
                import boto3
                def secret():
                    return boto3.client("ssm").get_parameter(Name=os.environ["WEBHOOK_SECRET_PARAMETER"],WithDecryption=True)["Parameter"]["Value"]
                return WebhookDispatcher(secret,os.environ["WEBHOOK_HOST"]).invoke(rid,expiry,auth_expiry)
        return dispatch(event,Lazy(),cfg,int(time.time()),LazyWebhook())
    except Exception:
        return _response(503,{"error":"pilot_unavailable"})
