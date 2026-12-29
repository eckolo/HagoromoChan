"""Local deterministic contract tests; JWT claims are fixtures, not signatures."""
import base64
import copy
import datetime as dt
import json
import unittest
from dataclasses import replace
from unittest.mock import patch
from types import SimpleNamespace

import receiver
from receiver import MAX_BODY, Config, Invalid, canonical_bytes, digest, dispatch, parse_json

START = 1800000000
NOW = START + 20
END = START + 86400
ISS = "https://idp.example.invalid/"
AUD = "m81-pilot-publication"
PUB = Config("publisher", "m81-synthetic-fixture", START, END, ISS, AUD,
             "publisher-sub", "pilot:publish")
AN = Config("analyst", "m81-synthetic-fixture", START, END, ISS,
            "m81-pilot-analysis", "analyst-sub", "pilot:analyze")
ISSUE = "c6d8bc0c-239f-47ef-9df2-26435ac81a95"
ARTICLE = "44fdcd40-a8ee-4e21-905b-e94bb97dd784"
CLAIM = "aa02f91a-e48b-4d29-a40f-f3a314569fd5"


def stamp(sec):
    return dt.datetime.fromtimestamp(sec, dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def edition():
    return {"schema_version": 1, "edition_id": ISSUE, "edition_kind": "regular",
            "issued_at": stamp(NOW), "coverage_start": stamp(START),
            "coverage_end": stamp(NOW - 2), "correction_of": None,
            "sources": [{"source_kind": "synthetic", "status": "fetched"}],
            "articles": [{"article_id": ARTICLE, "headline": "架空記事",
                          "summary": "合成例：実情報ではない。",
                          "source_kind": "synthetic", "source_url": "https://example.invalid/article-1",
                          "source_at": stamp(START + 4)}]}


def rpc(method, params=None, request_id=1):
    result = {"jsonrpc": "2.0", "method": method, "params": params or {}}
    if request_id is not None:
        result["id"] = request_id
    return result


def call(name, args=None):
    return rpc("tools/call", {"name": name, "arguments": args or {}})


def event(config=PUB, req=None):
    if req is None:
        req = call("publish_news_issue", edition())
    return {
        "version": "2.0", "routeKey": "POST /mcp/" + config.role,
        "requestContext": {"http": {"method": "POST"}, "authorizer": {"jwt": {
            "claims": {"iss": config.issuer, "sub": config.subject, "aud": config.audience,
                       "exp": str(END), "nbf": str(START), "iat": str(START),
                       "scope": config.scope}, "scopes": [config.scope]}}},
        "headers": {"content-type": "application/json", "accept": "application/json, text/event-stream"},
        "body": json.dumps(req, ensure_ascii=False), "isBase64Encoded": False,
    }


def env(config=PUB):
    return {"PILOT_ROLE": config.role, "PILOT_FEED": config.feed,
            "PILOT_START_EPOCH": str(config.start), "PILOT_END_EPOCH": str(config.end),
            "JWT_ISSUER": config.issuer, "JWT_AUDIENCE": config.audience,
            "JWT_SUBJECT": config.subject, "JWT_SCOPE": config.scope,
            "PILOT_ALLOWED_DIGESTS": digest(edition())}


class FakeLedger:
    def __init__(self):
        self.calls = []
        self.saved = {}

    def publish(self, edition, digest, now):
        self.calls.append(("publish", copy.deepcopy(edition), digest, now))
        self.saved[edition["edition_id"]] = copy.deepcopy(edition)
        return {"status": "accepted", "edition_id": edition["edition_id"]}

    def pending(self, now):
        self.calls.append(("pending", now))
        return {"pending": [{"edition_id": key, "stored_at": now} for key in self.saved],
                "manual_review": []}

    def claim(self, edition_id, claim_id, now):
        self.calls.append(("claim", edition_id, claim_id, now))
        return {"edition": copy.deepcopy(self.saved[edition_id]), "claim_id": claim_id,
                "lease_until": now + 30, "version": 1}

    def commit(self, edition_id, claim_id, result, digest, now):
        self.calls.append(("commit", edition_id, claim_id, copy.deepcopy(result), digest, now))
        return {"status": "accepted", "edition_id": edition_id}


class TransportTests(unittest.TestCase):
    def setUp(self):
        self.ledger = FakeLedger()

    def run_event(self, e, cfg=PUB, now=NOW):
        result = dispatch(e, self.ledger, cfg, now)
        return result["statusCode"], json.loads(result["body"]) if result["body"] else None

    def reject(self, e, cfg=PUB, now=NOW):
        old = len(self.ledger.calls)
        status, data = self.run_event(e, cfg, now)
        self.assertTrue(status != 200 or "error" in data or data["result"]["isError"])
        self.assertEqual(len(self.ledger.calls), old)

    def test_publish_and_analyst_flow_role_split(self):
        status, msg = self.run_event(event())
        self.assertEqual(status, 200)
        self.assertEqual(msg["result"]["structuredContent"]["edition_id"], ISSUE)
        self.assertFalse(msg["result"]["isError"])
        self.assertEqual(self.ledger.calls[-1], ("publish", edition(), digest(edition()), NOW))
        status, msg = self.run_event(event(AN, call("list_pending_news")), AN)
        self.assertEqual(msg["result"]["structuredContent"]["pending"], [{"edition_id": ISSUE, "stored_at": NOW}])
        args = {"edition_id": ISSUE, "claim_id": CLAIM}
        status, msg = self.run_event(event(AN, call("claim_news_issue", args)), AN)
        self.assertEqual(msg["result"]["structuredContent"]["edition"], edition())
        result = {"outcome": "report", "summary": "合成結果（送信不可）"}
        status, msg = self.run_event(event(AN, call("commit_news_issue", {**args, "result": result})), AN)
        self.assertEqual(msg["result"]["structuredContent"]["status"], "accepted")
        self.assertEqual(self.ledger.calls[-1], ("commit", ISSUE, CLAIM, result, digest(result), NOW))
        self.reject(event(PUB, call("list_pending_news")))
        self.reject(event(AN, call("publish_news_issue", edition())), AN)

    def test_initialize_legacy_tool_list_ping_notification(self):
        init = rpc("initialize", {"protocolVersion": "2025-11-25",
                                  "capabilities": {}, "clientInfo": {"name": "fixture", "version": "1"}})
        status, msg = self.run_event(event(PUB, init))
        self.assertEqual(status, 200)
        self.assertEqual(msg["result"]["protocolVersion"], "2025-11-25")
        for cfg, wanted in [(PUB, ["publish_news_issue"]),
                            (AN, ["list_pending_news", "claim_news_issue", "commit_news_issue"])]:
            _, msg = self.run_event(event(cfg, rpc("tools/list")), cfg)
            self.assertEqual([t["name"] for t in msg["result"]["tools"]], wanted)
            self.assertTrue(all(t["inputSchema"]["additionalProperties"] is False for t in msg["result"]["tools"]))
        self.assertEqual(self.run_event(event(PUB, rpc("ping"))), (200, {"jsonrpc": "2.0", "id": 1, "result": {}}))
        self.assertEqual(self.run_event(event(PUB, rpc("notifications/initialized", request_id=None))), (202, None))
        self.reject(event(PUB, rpc("tools/call", {"name": "publish_news_issue", "arguments": edition()}, request_id=None)))
        self.assertEqual(self.ledger.calls, [])

    def test_exact_auth_route_claims_issuer_subject_aud_scope(self):
        for claim, value in [
            ("iss", "https://wrong.example.invalid/"), ("sub", AN.subject), ("aud", AN.audience),
            ("aud", [PUB.audience, AN.audience]), ("aud", None),
            ("scope", AN.scope), ("exp", str(NOW)), ("exp", str(NOW - 1)),
            ("exp", True), ("exp", str(NOW) + ".0"), ("nbf", NOW + 1),
            ("iat", NOW + 1),
        ]:
            with self.subTest(claim=claim, value=value):
                e = event()
                e["requestContext"]["authorizer"]["jwt"]["claims"][claim] = value
                self.assertEqual(self.run_event(e)[0], 403)
        for key in ("aud", "sub", "scope", "exp", "iss"):
            e = event()
            del e["requestContext"]["authorizer"]["jwt"]["claims"][key]
            self.reject(e)
        e = event()
        e["requestContext"]["authorizer"]["jwt"]["scopes"] = [AN.scope]
        self.reject(e)
        for route in ("POST /mcp/analyst", "POST/mcp/publisher"):
            e = event()
            e["routeKey"] = route
            self.reject(e)
        e = event()
        e["requestContext"].pop("authorizer")
        e["headers"]["authorization"] = "Bearer fixture-not-a-jwt-authorizer"
        self.reject(e)
        e = event()
        e["version"] = "1.0"
        self.reject(e)
        self.assertFalse(self.ledger.calls)

    def test_pilot_window_and_config_gate(self):
        self.reject(event(), now=START - 1)
        self.reject(event(), now=END)
        self.reject(event(), now=END + 1)
        self.assertEqual(self.run_event(event(), replace(PUB, end=START + 7 * 86400 + 1))[0], 503)
        self.assertEqual(self.run_event(event(), replace(PUB, feed="real-feed"))[0], 503)
        self.assertFalse(self.ledger.calls)

    def test_origin_get_and_content_headers(self):
        e = event()
        e["headers"]["Origin"] = "https://attacker.example.invalid/"
        self.assertEqual(self.run_event(e)[0], 403)
        e = event()
        e["requestContext"]["http"]["method"] = "GET"
        e["routeKey"] = "GET /mcp/publisher"
        r = dispatch(e, self.ledger, PUB, NOW)
        self.assertEqual(r["statusCode"], 405)
        self.assertEqual(r["headers"]["allow"], "POST")
        del e["requestContext"]["authorizer"]
        self.assertEqual(self.run_event(e)[0], 403)
        e = event()
        e["headers"]["content-type"] = "text/plain"
        self.assertEqual(self.run_event(e)[0], 415)
        e = event()
        e["headers"]["accept"] = "text/event-stream"
        self.assertEqual(self.run_event(e)[0], 406)
        e = event()
        e["headers"]["mcp-protocol-version"] = "2026-07-28"
        self.reject(e)
        self.assertFalse(self.ledger.calls)

    def test_json_limits_and_duplicate_keys(self):
        invalid = [b'{"a":1,"\\u0061":2}', b'{"nested":{"x":1,"x":2}}',
                   b'{"n":1e0}', b'{"n":-0.0}', b'{"n":9007199254740992}',
                   b'{"n":NaN}', b'{"n":Infinity}', b'"\\ud800"', b'"\\udc00"',
                   b'"\xff"', b'[' * 18 + b']' * 18, b'[' + b'0,' * 4096 + b'0]',
                   b' ' * (MAX_BODY + 1)]
        for raw in invalid:
            with self.subTest(raw=raw[:25]):
                with self.assertRaises(Invalid):
                    parse_json(raw)
                e = event()
                e["body"] = base64.b64encode(raw).decode()
                e["isBase64Encoded"] = True
                self.reject(e)
        e = event()
        e["body"] = "not base64!"
        e["isBase64Encoded"] = True
        self.reject(e)
        self.assertEqual(parse_json(b'{"max":9007199254740991,"min":-9007199254740991}'),
                         {"max": 9007199254740991, "min": -9007199254740991})

    def test_schema_no_owner_command_thread_real_source_invalid_time(self):
        for extra in ("feed", "owner", "command", "thread_id", "token"):
            e = edition()
            e[extra] = "unexpected"
            self.reject(event(PUB, call("publish_news_issue", e)))
        for key, value in [("schema_version", True), ("schema_version", 2),
                           ("edition_id", ISSUE.upper()), ("edition_kind", "real"),
                           ("issued_at", stamp(NOW + 1)), ("coverage_start", stamp(START - 1)),
                           ("coverage_end", stamp(NOW + 1)), ("coverage_end", "2026-02-31T00:00:00Z"),
                           ("correction_of", ARTICLE)]:
            e = edition()
            e[key] = value
            with self.subTest(key=key):
                self.reject(event(PUB, call("publish_news_issue", e)))
        for key, value in [("source_at", stamp(NOW)), ("source_kind", "official"),
                           ("source_url", "https://news.example.com/post"),
                           ("source_url", "https://example.invalid@evil.example.com/x"),
                           ("headline", "x" * 201)]:
            e = edition()
            e["articles"][0][key] = value
            self.reject(event(PUB, call("publish_news_issue", e)))
        e = edition()
        e["articles"].append(copy.deepcopy(e["articles"][0]))
        self.reject(event(PUB, call("publish_news_issue", e)))
        e = edition()
        e["sources"][0]["status"] = "unavailable"
        self.reject(event(PUB, call("publish_news_issue", e)))

    def test_correction_and_empty_source(self):
        e = edition()
        e["edition_kind"] = "correction"
        self.reject(event(PUB, call("publish_news_issue", e)))
        e["correction_of"] = ISSUE
        self.reject(event(PUB, call("publish_news_issue", e)))
        e["correction_of"] = ARTICLE
        self.assertEqual(self.run_event(event(PUB, call("publish_news_issue", e)))[0], 200)
        for status in ("unavailable", "no_results"):
            e = edition()
            e["articles"] = []
            e["sources"][0]["status"] = status
            self.assertEqual(self.run_event(event(PUB, call("publish_news_issue", e)))[0], 200)

    def test_commit_schema_excludes_destination(self):
        for r in [{"outcome": "report", "summary": "fake", "thread": "do not route"},
                  {"outcome": "report", "summary": ""},
                  {"outcome": "send", "summary": "fake"}]:
            self.reject(event(AN, call("commit_news_issue", {
                "edition_id": ISSUE, "claim_id": CLAIM, "result": r})), AN)
        self.assertFalse(self.ledger.calls)

    def test_ledger_error_is_safe_tool_failure(self):
        class FixtureError(Exception):
            def __init__(self, code, message):
                super().__init__(message)
                self.code = code
                self.message = message
        safe_code = "conflict"
        self.ledger.publish = lambda *args: (_ for _ in ()).throw(
            FixtureError(safe_code, "HIDDEN request token or source body"))
        with patch.dict("sys.modules", {"ledger": SimpleNamespace(LedgerError=FixtureError)}):
            status, msg = self.run_event(event())
        self.assertEqual(status, 200)
        self.assertTrue(msg["result"]["isError"])
        self.assertEqual(msg["result"]["structuredContent"], {"status": "error", "code": "conflict"})
        self.assertNotIn("HIDDEN", json.dumps(msg))
        safe_code = "HIDDEN bearer and token"
        with patch.dict("sys.modules", {"ledger": SimpleNamespace(LedgerError=FixtureError)}):
            status, msg = self.run_event(event())
        self.assertEqual(msg["result"]["structuredContent"]["code"], "ledger_error")
        self.assertNotIn("HIDDEN", json.dumps(msg))

    def test_rfc8785_golden_utf16_order_and_unicode(self):
        data = {"\u20ac": "Euro Sign", "\r": "Carriage Return", "\ufb33": "Hebrew Letter Dalet With Dagesh",
                "1": "One", "\U0001f600": "Emoji: Grinning Face", "\u0080": "Control",
                "\u00f6": "Latin Small Letter O With Diaeresis"}
        expected = ('{"\\r":"Carriage Return","1":"One","\u0080":"Control",'
                    '"\u00f6":"Latin Small Letter O With Diaeresis","\u20ac":"Euro Sign",'
                    '"\U0001f600":"Emoji: Grinning Face","\ufb33":"Hebrew Letter Dalet With Dagesh"}')
        self.assertEqual(canonical_bytes(data), expected.encode("utf-8"))
        self.assertEqual(digest(parse_json(b'{"b":1,"a":"\\u00e9"}')), digest({"a": "é", "b": 1}))
        self.assertNotEqual(digest({"x": "é"}), digest({"x": "e\u0301"}))
        self.assertNotEqual(digest({"a": [1, 2]}), digest({"a": [2, 1]}))
        self.assertEqual(canonical_bytes({"z": "\x00\x1f\r\n\t\b\f/\"\\"}),
                         b'{"z":"\\u0000\\u001f\\r\\n\\t\\b\\f/\\\"\\\\"}')
        for obj in ({"x": 0.1}, {"x": 2**53}, {"x": "\ud800"}):
            with self.assertRaises(Invalid):
                canonical_bytes(obj)

    def invoke_handler(self, e, environment):
        fixture = SimpleNamespace(Ledger=SimpleNamespace(from_environment=lambda: self.ledger))
        with patch.dict("os.environ", environment, clear=True), patch.dict("sys.modules", {"ledger": fixture}), patch.object(receiver.time, "time", return_value=NOW):
            raw = receiver.handler(e, None)
        return raw["statusCode"], json.loads(raw["body"]) if raw["body"] else None

    def test_production_allowlist_mandatory_and_bounded(self):
        h = digest(edition())
        invalid = [None, "", h.upper(), h + "," + h, h + ",", " " + h, "a" * 63,
                   ",".join(f"{i:064x}" for i in range(17))]
        for bad in invalid:
            e = env()
            if bad is None:
                del e["PILOT_ALLOWED_DIGESTS"]
            else:
                e["PILOT_ALLOWED_DIGESTS"] = bad
            self.assertEqual(self.invoke_handler(event(), e)[0], 503)
        self.assertFalse(self.ledger.calls)
        e = env()
        e["PILOT_ALLOWED_DIGESTS"] = ",".join(f"{i:064x}" for i in range(15)) + "," + h
        status, msg = self.invoke_handler(event(), e)
        self.assertEqual(status, 200)
        self.assertEqual(msg["result"]["structuredContent"]["status"], "accepted")
        self.assertEqual(len(self.ledger.calls), 1)

    def test_production_digest_rejects_nonregistered_before_transaction(self):
        bad = edition()
        bad["articles"][0]["summary"] = "unregistered content despite valid schema"
        status, msg = self.invoke_handler(event(PUB, call("publish_news_issue", bad)), env())
        self.assertEqual(status, 200)
        self.assertTrue(msg["result"]["isError"])
        self.assertEqual(msg["result"]["structuredContent"]["code"], "unregistered_fixture")
        self.assertFalse(self.ledger.calls)
        status, msg = self.invoke_handler(event(), env())
        self.assertFalse(msg["result"]["isError"])
        self.assertEqual(self.ledger.calls[-1][2], digest(edition()))

    def test_production_result_summary_closed_set(self):
        for outcome, summaries in receiver.SYNTHETIC_SUMMARIES.items():
            for summary in summaries:
                status, result = self.invoke_handler(event(AN, call("commit_news_issue", {
                    "edition_id": ISSUE, "claim_id": CLAIM,
                    "result": {"outcome": outcome, "summary": summary}})), env(AN))
                self.assertEqual(status, 200)
                self.assertFalse(result["result"]["isError"])
        before = len(self.ledger.calls)
        for outcome, summary in [("report", "arbitrary"), ("report", "synthetic:duplicate"),
                                 ("skip", "synthetic:important"), ("skip", "synthetic:no-news ")]:
            status, result = self.invoke_handler(event(AN, call("commit_news_issue", {
                "edition_id": ISSUE, "claim_id": CLAIM,
                "result": {"outcome": outcome, "summary": summary}})), env(AN))
            self.assertEqual(status, 200)
            self.assertEqual(result["error"]["code"], -32602)
        self.assertEqual(len(self.ledger.calls), before)
        _, result = self.invoke_handler(event(AN, rpc("tools/list")), env(AN))
        schema = result["result"]["tools"][-1]["inputSchema"]["properties"]["result"]
        self.assertEqual(len(schema["oneOf"]), 2)

def modern_event(config=PUB, req=None, version=receiver.MODERN_VERSION):
    req = copy.deepcopy(req if req is not None else call("publish_news_issue", edition()))
    req["params"]["_meta"] = {
        receiver.META_VERSION: version,
        receiver.META_CAPABILITIES: {},
        receiver.META_CLIENT: {"name": "fixture", "version": "1.0"},
    }
    e = event(config, req)
    e["headers"].update({"MCP-Protocol-Version": version, "Mcp-Method": req["method"]})
    if req["method"] == "tools/call":
        e["headers"]["Mcp-Name"] = req["params"]["name"]
    return e


class ModernTransportTests(unittest.TestCase):
    def setUp(self):
        self.ledger = FakeLedger()
        self.events_calls = []
        self.service = SimpleNamespace(call=self.event_call)

    def event_call(self, method, params, now):
        self.events_calls.append((method, params, now))
        return {"events": []} if method == "events/list" else {"id": "fixture"}

    def run_event(self, e, cfg=PUB, service=None):
        raw = dispatch(e, self.ledger, cfg, NOW, service)
        return raw["statusCode"], json.loads(raw["body"]) if raw["body"] else None

    def reject(self, e, status, code, cfg=PUB, service=None):
        before = (len(self.ledger.calls), len(self.events_calls))
        got, msg = self.run_event(e, cfg, service)
        self.assertEqual(got, status)
        if code is not None:
            self.assertEqual(msg["error"]["code"], code)
        self.assertEqual((len(self.ledger.calls), len(self.events_calls)), before)
        return msg

    def test_discover_and_tools_modern_request_shape(self):
        e = modern_event(PUB, rpc("server/discover", request_id="discover-1"))
        s, msg = self.run_event(e)
        self.assertEqual(s, 200)
        r = msg["result"]
        self.assertEqual(msg["id"], "discover-1")
        self.assertEqual(r["resultType"], "complete")
        self.assertEqual(r["supportedVersions"], ["2026-07-28", "2025-11-25"])
        self.assertEqual(r["capabilities"], {"tools": {"listChanged": False}})
        self.assertEqual(r["_meta"], {receiver.META_SERVER: receiver.SERVER_INFO})
        self.assertEqual((r["ttlMs"], r["cacheScope"]), (0, "private"))
        for cfg, names in [(PUB, ["publish_news_issue"]),
                            (AN, ["list_pending_news", "claim_news_issue", "commit_news_issue"])]:
            e = modern_event(cfg, rpc("tools/list"))
            body = json.loads(e["body"])
            del body["params"]["_meta"][receiver.META_CLIENT]
            e["body"] = json.dumps(body)
            s, msg = self.run_event(e, cfg)
            self.assertEqual(s, 200)
            self.assertEqual([t["name"] for t in msg["result"]["tools"]], names)
            self.assertEqual(msg["result"]["resultType"], "complete")
            self.assertEqual((msg["result"]["ttlMs"], msg["result"]["cacheScope"]), (0, "private"))
            self.assertEqual(msg["result"]["_meta"], {receiver.META_SERVER: receiver.SERVER_INFO})
        self.assertFalse(self.ledger.calls)

    def test_modern_publish_call_without_prior_handshake_and_base64_name(self):
        e = modern_event()
        e["headers"]["Mcp-Name"] = "=?base64?" + base64.b64encode(b"publish_news_issue").decode() + "?="
        status, msg = self.run_event(e)
        self.assertEqual(status, 200)
        self.assertEqual(msg["result"]["resultType"], "complete")
        self.assertFalse(msg["result"]["isError"])
        self.assertEqual(msg["result"]["structuredContent"]["edition_id"], ISSUE)
        self.assertEqual(self.ledger.calls[-1], ("publish", edition(), digest(edition()), NOW))
        # Production content fences remain active after modern routing.
        cfg = replace(PUB, allowed_digests=(digest(edition()),))
        bad = edition()
        bad["articles"][0]["headline"] = "unregistered synthetic text"
        before = len(self.ledger.calls)
        s, msg = self.run_event(modern_event(cfg, call("publish_news_issue", bad)), cfg)
        self.assertEqual(s, 200)
        self.assertEqual(msg["result"]["resultType"], "complete")
        self.assertTrue(msg["result"]["isError"])
        self.assertEqual(msg["result"]["structuredContent"]["code"], "unregistered_fixture")
        self.assertEqual(len(self.ledger.calls), before)

    def test_missing_and_mismatched_meta_headers(self):
        for key in ("MCP-Protocol-Version", "Mcp-Method", "Mcp-Name"):
            e = modern_event()
            del e["headers"][key]
            self.reject(e, 400, -32020)
        for key, value in [("MCP-Protocol-Version", "2025-11-25"),
                           ("Mcp-Method", "TOOLS/CALL"), ("Mcp-Name", "claim_news_issue"),
                           ("Mcp-Name", "=?base64?!!!?="), ("Mcp-Name", " publish_news_issue"),
                           ("Mcp-Param-unapproved", "x")]:
            e = modern_event()
            e["headers"][key] = value
            self.reject(e, 400, -32020)
        for missing in ("_meta", receiver.META_VERSION, receiver.META_CAPABILITIES):
            e = modern_event()
            body = json.loads(e["body"])
            if missing == "_meta":
                del body["params"]["_meta"]
            else:
                del body["params"]["_meta"][missing]
            e["body"] = json.dumps(body)
            self.reject(e, 400, -32602)
        for key, value in [(receiver.META_CLIENT, {"name": 12, "version": "1"}),
                           (receiver.META_CAPABILITIES, []), (receiver.META_VERSION, 20260728)]:
            e = modern_event()
            body = json.loads(e["body"])
            body["params"]["_meta"][key] = value
            e["body"] = json.dumps(body)
            self.reject(e, 400, -32602)
        msg = self.reject(modern_event(version="2099-01-01"), 400, -32022)
        self.assertEqual(msg["error"]["data"], {
            "supported": ["2026-07-28", "2025-11-25"], "requested": "2099-01-01"})
        e = modern_event()
        body = json.loads(e["body"])
        body["params"]["_meta"]["untrusted"] = "client-asserted scope"
        body["params"]["_meta"][receiver.META_CLIENT]["name"] = AN.subject
        e["body"] = json.dumps(body)
        del e["requestContext"]["authorizer"]
        self.reject(e, 403, None)

    def test_modern_removed_unsupported_and_no_execution(self):
        for method in ("ping", "initialize", "subscriptions/listen", "resources/list", "invented/method"):
            self.reject(modern_event(PUB, rpc(method)), 404, -32601)
        self.reject(modern_event(PUB, rpc("notifications/initialized", request_id=None)), 400, -32600)
        self.reject(modern_event(PUB, rpc("tools/list", {"cursor": "unsupported"})), 400, -32602)
        self.reject(modern_event(PUB, call("list_pending_news")), 400, -32602)
        e = modern_event()
        e["requestContext"]["http"]["method"] = "DELETE"
        e["routeKey"] = "DELETE /mcp/publisher"
        self.reject(e, 405, None)
        self.assertEqual(self.run_event(event(PUB, rpc("ping"))),
                         (200, {"jsonrpc": "2.0", "id": 1, "result": {}}))

    def test_events_opt_in_only_analyst_auth_and_version(self):
        e = modern_event(AN, rpc("server/discover"))
        _, msg = self.run_event(e, AN)
        self.assertNotIn("events", msg["result"]["capabilities"])
        _, msg = self.run_event(e, AN, self.service)
        self.assertEqual(msg["result"]["capabilities"]["events"], {})
        init = rpc("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                                  "clientInfo": {"name": "fixture", "version": "1"}})
        _, msg = self.run_event(event(AN, init), AN, self.service)
        self.assertEqual(msg["result"]["capabilities"]["events"], {})
        self.assertNotIn("resultType", msg["result"])
        _, msg = self.run_event(modern_event(PUB, rpc("server/discover")), PUB, self.service)
        self.assertNotIn("events", msg["result"]["capabilities"])
        self.reject(modern_event(PUB, rpc("events/list")), 404, -32601, PUB, self.service)
        self.reject(modern_event(AN, rpc("events/list")), 404, -32601, AN)
        for method in receiver.EVENT_METHODS:
            status, msg = self.run_event(modern_event(AN, rpc(method)), AN, self.service)
            self.assertEqual(status, 200)
            self.assertEqual(msg["result"]["resultType"], "complete")
            self.assertEqual(self.events_calls[-1], (method, {}, NOW))
        status, msg = self.run_event(event(AN, rpc("events/list")), AN, self.service)
        self.assertEqual(status, 200)
        self.assertNotIn("resultType", msg["result"])
        e = modern_event(AN, rpc("events/subscribe"))
        e["headers"]["Mcp-Method"] = "events/unsubscribe"
        self.reject(e, 400, -32020, AN, self.service)
        e = modern_event(AN, rpc("events/list"))
        e["requestContext"]["authorizer"]["jwt"]["claims"]["sub"] = PUB.subject
        self.reject(e, 403, None, AN, self.service)

    def test_event_errors_never_echo_callback_text(self):
        class EventsError(Exception):
            def __init__(self, code, reason):
                self.code = code
                self.reason = reason
                self.message = "PRIVATE_CALLBACK_SECRET"
        for reason, expected in [("unsafe_destination", "challenge_failed"), ("timeout", "timeout"),
                                 ("PRIVATE_CALLBACK_SECRET", "challenge_failed")]:
            service = SimpleNamespace(call=lambda *args: (_ for _ in ()).throw(EventsError(-32015, reason)))
            with patch.dict("sys.modules", {"events": SimpleNamespace(EventsError=EventsError)}):
                status, msg = self.run_event(modern_event(AN, rpc("events/subscribe")), AN, service)
            self.assertEqual(status, 400)
            self.assertEqual(msg["error"]["code"], -32015)
            self.assertEqual(msg["error"]["data"], {"reason": expected})
            self.assertNotIn("PRIVATE_CALLBACK_SECRET", json.dumps(msg))

    def test_production_event_factory_passes_exp_only_after_authorization(self):
        factory_calls = []
        def factory(**kwargs):
            factory_calls.append(kwargs)
            return self.service
        service_mod = SimpleNamespace(EventsService=SimpleNamespace(from_environment=factory))
        fixture = SimpleNamespace(Ledger=SimpleNamespace(from_environment=lambda: self.ledger))
        environment = env(AN)
        environment["PILOT_EVENTS_ENABLED"] = "YES"
        valid = modern_event(AN, rpc("events/list"))
        bad = copy.deepcopy(valid)
        del bad["requestContext"]["authorizer"]
        invalid_header = copy.deepcopy(valid)
        invalid_header["headers"]["Mcp-Method"] = "events/subscribe"
        with patch.dict("os.environ", environment, clear=True), patch.dict("sys.modules",
                {"ledger": fixture, "events": service_mod}), patch.object(receiver.time, "time", return_value=NOW):
            self.assertEqual(receiver.handler(bad, None)["statusCode"], 403)
            self.assertEqual(receiver.handler(invalid_header, None)["statusCode"], 400)
            self.assertFalse(factory_calls)
            raw = receiver.handler(valid, None)
        self.assertEqual(raw["statusCode"], 200)
        self.assertEqual(factory_calls, [{"auth_expires": END}])
        self.assertEqual(self.events_calls, [("events/list", {}, NOW)])


if __name__ == "__main__":
    unittest.main()
