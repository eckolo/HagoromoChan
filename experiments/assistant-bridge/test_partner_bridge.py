"""Real loopback HTTP and physical temporary SQLite tests; no remote calls."""
import concurrent.futures
import datetime as dt
import hashlib
import http.client
import json
import secrets
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import uuid
from pathlib import Path

import partner_bridge as p

NOW = 1798624800
# Deliberately independent of TOOL_SPECS (negative mutation checks below).
EXPECTED = {
    "dot": {"partner_request_create", "partner_request_status", "partner_result_get"},
    "bot": {"partner_request_get", "partner_result_submit"},
}
VERSIONS = ("2025-03-26", "2025-06-18", "2025-11-25", "2026-07-28")


def stamp(value):
    return dt.datetime.fromtimestamp(value, dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def fixture_id():
    return str(uuid.uuid4())


class Bridge(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.path = Path(self.directory.name) / "bridge.sqlite"
        self.now = NOW
        self.tokens = {role: secrets.token_urlsafe(32) for role in ("dot", "bot")}
        self.grants = p.Grants(*(p.Grant.from_token(role, self.tokens[role], NOW + 3600)
                                for role in ("dot", "bot")))
        self.start()
        self.addCleanup(self.stop)

    def start(self):
        self.ledger = p.Ledger(self.path, clock=lambda: self.now)
        self.listeners = {}
        self.threads = []
        for role in ("dot", "bot"):
            server = p.ProbeServer(self.ledger, self.grants, role, enable_local_probe=True)
            thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": .01})
            thread.start()
            self.listeners[role] = server
            self.threads.append(thread)

    def stop(self):
        for server in self.listeners.values():
            server.shutdown()
            server.server_close()
        for thread in self.threads:
            thread.join(2)
            self.assertFalse(thread.is_alive())
        self.listeners = {}
        self.threads = []

    def restart(self):
        self.stop()
        self.start()

    def http(self, role, req=None, *, token="default", path="/mcp", method="POST",
             extra=None, raw=None):
        server = self.listeners[role]
        headers = {"Host": server.local_host, "Content-Type": "application/json",
                   "Accept": "application/json, text/event-stream"}
        if token == "default":
            token = self.tokens[role]
        if token is not None:
            headers["Authorization"] = "Bearer " + token
        if extra:
            headers.update(extra)
        body = raw if raw is not None else (json.dumps(req).encode() if req is not None else None)
        conn = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=4)
        try:
            conn.request(method, path, body, headers)
            res = conn.getresponse()
            payload = res.read()
            return res.status, dict(res.getheaders()), json.loads(payload) if payload else None
        finally:
            conn.close()

    def request(self, role, method, params=None, *, modern=False, rid="correlation", **kwargs):
        params = dict(params or {})
        headers = dict(kwargs.pop("extra", {}))
        if modern:
            params["_meta"] = {
                "io.modelcontextprotocol/protocolVersion": "2026-07-28",
                "io.modelcontextprotocol/clientCapabilities": {},
                "io.modelcontextprotocol/clientInfo": {"name": "fixture-client", "version": "1"}
            }
            defaults = {"MCP-Protocol-Version": "2026-07-28", "Mcp-Method": method}
            if method == "tools/call":
                defaults["Mcp-Name"] = params["name"]
            defaults.update(headers)
            headers = defaults
        req = {"jsonrpc": "2.0", "method": method, "params": params}
        if rid is not None:
            req["id"] = rid
        return self.http(role, req, extra=headers, **kwargs)

    def call(self, role, name, args, *, modern=False, status=200, **kwargs):
        got, headers, body = self.request(role, "tools/call",
            {"name": name, "arguments": args}, modern=modern, **kwargs)
        self.assertEqual(got, status, body)
        self.assertEqual(body["id"], "correlation")
        if status != 200:
            self.assertIn("error", body)
            return body["error"]
        result = body["result"]
        if modern:
            self.assertEqual(result["resultType"], "complete")
        self.assertEqual(json.loads(result["content"][0]["text"]), result["structuredContent"])
        self.assertEqual(result["isError"], "error" in result["structuredContent"])
        return result["structuredContent"]

    def args(self, *, offset=1800, **updates):
        return {"request_id": fixture_id(), "partner": "fumibato-probe", "kind": "bridge_probe",
                "query": "PING:" + secrets.token_hex(16).upper(),
                "expires_at": stamp(self.now + offset), **updates}

    def create(self, args=None, **kwargs):
        args = args if args is not None else self.args()
        value = self.call("dot", "partner_request_create", args, **kwargs)
        self.assertEqual(value["state"], "pending")
        self.assertEqual(value["request_id"], args["request_id"])
        independent = hashlib.sha256(json.dumps(args, ensure_ascii=True, sort_keys=True,
                            separators=(",", ":")).encode("ascii")).hexdigest()
        self.assertEqual(value["input_digest"], independent)
        return args, value

    def result(self, args, *, modern=False, **updates):
        request = self.call("bot", "partner_request_get", {"request_id": args["request_id"]},
                            modern=modern)
        self.assertEqual(set(request), {"request_id", "partner", "kind", "query", "expires_at",
                                       "input_digest"})
        self.assertEqual({k: request[k] for k in args}, args)
        return {"request_id": args["request_id"], "result_id": fixture_id(),
                "result": {"kind": "bridge_probe", "input_digest": request["input_digest"],
                           "response": "PONG:" + args["query"][5:]}, **updates}

    def assert_error(self, got, code):
        self.assertEqual(got, {"error": code})

    def list_names(self, role, modern):
        status, headers, data = self.request(role, "tools/list", modern=modern)
        self.assertEqual(status, 200)
        self.assertEqual(headers["Content-Type"], "application/json")
        self.assertEqual(headers["Cache-Control"], "no-store")
        self.assertNotIn("Mcp-Session-Id", headers)
        self.assertEqual(data["id"], "correlation")
        entries = data["result"]["tools"]
        names = [x["name"] for x in entries]
        self.assertEqual(len(names), len(set(names)))
        self.assertEqual(set(names), EXPECTED[role])
        for item in entries:
            self.assertEqual(item["inputSchema"]["type"], "object")
            self.assertFalse(item["inputSchema"]["additionalProperties"])
            self.assertEqual(set(item["inputSchema"]["properties"]), set(item["inputSchema"]["required"]))
        if modern:
            self.assertEqual(data["result"]["resultType"], "complete")
            self.assertEqual(data["result"]["cacheScope"], "private")
            self.assertEqual(data["result"]["ttlMs"], 0)
        return names

    def test_default_off_and_loopback(self):
        with self.assertRaisesRegex(p.Rejected, "disabled"):
            p.ProbeServer(self.ledger, self.grants, "bot")
        for server in self.listeners.values():
            self.assertEqual(server.server_address[0], "127.0.0.1")
        self.assertNotEqual(self.listeners["dot"].server_port, self.listeners["bot"].server_port)

    def test_grant_missing_wrong_and_scope(self):
        for role in EXPECTED:
            with self.subTest(role=role):
                other = "bot" if role == "dot" else "dot"
                self.assertEqual(self.request(role, "tools/list", token=None)[0], 401)
                self.assertEqual(self.request(role, "tools/list", token=secrets.token_urlsafe(32))[0], 401)
                self.assertEqual(self.request(role, "tools/list", token=self.tokens[other])[0], 403)
                self.assertEqual(self.request(role, "tools/list")[0], 200)

    def test_ledger_role_guard_independent_of_discovery(self):
        wrong = p.Grant.from_token("bot", self.tokens["bot"], NOW + 3600)
        with self.assertRaisesRegex(p.Rejected, "forbidden"):
            self.ledger.create(self.args(), wrong)
        with self.assertRaisesRegex(p.Rejected, "forbidden"):
            self.ledger.create(self.args(), None)

    def test_grant_duplicate_rejected(self):
        token = secrets.token_urlsafe(32)
        with self.assertRaisesRegex(p.Rejected, "duplicate_grant"):
            p.Grants(p.Grant.from_token("dot", token, NOW+3600),
                     p.Grant.from_token("bot", token, NOW+3600))

    def test_grant_expiry_and_rotation(self):
        self.now += 3600
        self.assertEqual(self.request("bot", "tools/list")[0], 401)
        self.now = NOW
        old = self.tokens["bot"]
        self.tokens["bot"] = secrets.token_urlsafe(32)
        self.grants = p.Grants(*(p.Grant.from_token(role, self.tokens[role], NOW + 3600)
                                for role in ("dot", "bot")))
        self.restart()
        self.assertEqual(self.request("bot", "tools/list", token=old)[0], 401)
        self.assertEqual(self.request("bot", "tools/list")[0], 200)

    def test_route_denial_and_dns_rebinding(self):
        for role in EXPECTED:
            for path in ("/", "/api", "/api/messages", "/health", "/mcp/", "/mcp?x=1",
                         "/%6dcp", "/files", "/sse", "/events", "/dot", "/bot", "http://127.0.0.1/mcp"):
                for method in ("GET", "POST"):
                    with self.subTest(role=role, path=path, method=method):
                        self.assertEqual(self.http(role, path=path, method=method)[0], 404)
            self.assertEqual(self.request(role, "tools/list", extra={"Host": "example.invalid"})[0], 403)
            self.assertEqual(self.request(role, "tools/list", extra={"Origin": "https://example.invalid"})[0], 403)
            self.assertEqual(self.request(role, "tools/list",
                extra={"Origin": "http://" + self.listeners[role].local_host})[0], 200)
            for method in ("GET", "HEAD", "DELETE", "OPTIONS", "CONNECT"):
                self.assertEqual(self.http(role, method=method)[0], 405)

    def test_legacy_handshake_and_id(self):
        for role in EXPECTED:
            for version in VERSIONS[:-1]:
                status, headers, body = self.request(role, "initialize", {
                    "protocolVersion": version, "capabilities": {},
                    "clientInfo": {"name": "fixture", "version": "1"}}, rid=123)
                self.assertEqual((status, body["id"]), (200, 123))
                self.assertEqual(body["result"]["protocolVersion"], version)
                self.assertEqual(set(body["result"]["capabilities"]), {"tools"})
                self.assertNotIn("Mcp-Session-Id", headers)
                self.assertEqual(self.request(role, "notifications/initialized", rid=None,
                    extra={"MCP-Protocol-Version": version})[0], 202)
                self.assertEqual(self.request(role, "ping", extra={"MCP-Protocol-Version": version})[2]["result"], {})
                self.list_names(role, False)

    def test_modern_discovery(self):
        for role in EXPECTED:
            result = self.request(role, "server/discover", modern=True)[2]["result"]
            self.assertEqual(set(result["supportedVersions"]), set(VERSIONS))
            self.assertEqual(set(result["capabilities"]), {"tools"})
            self.assertEqual(result["resultType"], "complete")
            self.assertEqual(result["ttlMs"], 0)
            self.assertEqual(result["cacheScope"], "private")
            self.list_names(role, True)
            self.assertEqual(self.request(role, "ping", modern=True)[2]["result"]["resultType"], "complete")

    def test_modern_header_and_version_mismatch(self):
        self.assertEqual(self.request("bot", "tools/list", modern=True,
            extra={"Mcp-Method": "ping"})[2]["error"]["code"], -32020)
        self.assertEqual(self.request("bot", "tools/call", {
            "name": "partner_request_get", "arguments": {"request_id": fixture_id()}},
            modern=True, extra={"Mcp-Name": "partner_result_submit"})[2]["error"]["code"], -32020)
        self.assertEqual(self.request("bot", "tools/list", extra={"Mcp-Method":"tools/list"})[0], 400)
        req = {"jsonrpc":"2.0", "id":8, "method":"server/discover", "params":{"_meta":{
            "io.modelcontextprotocol/protocolVersion": "2099-01-01",
            "io.modelcontextprotocol/clientCapabilities": {}}}}
        status, _, body = self.http("bot", req, extra={"MCP-Protocol-Version": "2099-01-01",
                                                      "Mcp-Method": "server/discover"})
        self.assertEqual(status, 400)
        self.assertEqual(body["error"]["code"], -32022)
        self.assertEqual(set(body["error"]["data"]["supported"]), set(VERSIONS))
        self.assertEqual(body["id"], 8)

    def test_session_header_rejected(self):
        for role in EXPECTED:
            self.assertEqual(self.request(role, "tools/list", extra={"Mcp-Session-Id":"foreign"})[0], 400)

    def test_format_limits_and_json_errors(self):
        for raw in (b"[]", b'{"jsonrpc":"2.0","jsonrpc":"2.0"}', b"\xff", b"{",
                    b'{"x":NaN}', b'{"x":1.0}', b'{"x":999999999999999999999}',
                    b'{"x":' + b"["*14 + b"0" + b"]"*14+b"}"):
            with self.subTest(raw=raw):
                self.assertEqual(self.http("dot", raw=raw)[0], 400)
        self.assertEqual(self.http("dot", raw=b" "*8193)[0], 413)
        self.assertEqual(self.request("dot", "tools/list", extra={"Content-Type":"text/plain"})[0], 415)
        self.assertEqual(self.request("dot", "tools/list", extra={"Accept":"text/event-stream"})[0], 406)
        self.assertEqual(self.request("dot", "tools/list", extra={"Content-Encoding":"gzip"})[0], 400)
        self.assertEqual(self.request("dot", "tools/list", extra={"Transfer-Encoding":"chunked"})[0], 400)

    def test_duplicate_auth_headers(self):
        server = self.listeners["bot"]
        body = b'{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
        lines = [
            "POST /mcp HTTP/1.1", "Host: "+server.local_host,
            "Authorization: Bearer "+self.tokens["bot"],
            "authorization: Bearer "+self.tokens["dot"],
            "Content-Type: application/json", "Accept: application/json",
            "Content-Length: "+str(len(body)), "", ""
        ]
        with socket.create_connection(("127.0.0.1", server.server_port), timeout=3) as sock:
            sock.sendall("\r\n".join(lines).encode()+body)
            self.assertIn(b" 400 ", sock.recv(1024).split(b"\r\n")[0])

    def test_exact_role_tools_and_cross_scope(self):
        whole = EXPECTED["dot"] | EXPECTED["bot"]
        for role in EXPECTED:
            for modern in (False, True):
                self.list_names(role, modern)
                for name in whole - EXPECTED[role]:
                    self.call(role, name, {}, modern=modern, status=403)
                for forbidden in ("send_message", "reply", "get_context", "claim_dispatch"):
                    self.assertEqual(self.request(role, "tools/call", {"name":forbidden,
                        "arguments":{}},modern=modern)[2]["error"]["code"], -32602)
                for method in ("resources/list", "events/list", "prompts/list", "sampling/createMessage"):
                    self.assertEqual(self.request(role, method, modern=modern)[2]["error"]["code"], -32601)

    def test_tool_registry_negative_control(self):
        original = p.TOOL_SPECS["partner_request_get"]
        try:
            del p.TOOL_SPECS["partner_request_get"]
            with self.assertRaises(AssertionError):
                self.list_names("bot", True)
            p.TOOL_SPECS["unwanted_extra"] = original
            with self.assertRaises(AssertionError):
                self.list_names("bot", True)
        finally:
            p.TOOL_SPECS.pop("unwanted_extra", None)
            p.TOOL_SPECS["partner_request_get"] = original

    def test_both_era_roundtrips(self):
        for modern in (False, True):
            args, pending = self.create(modern=modern)
            self.assertEqual(pending["dispatch_state"], "ready")
            self.assert_error(self.call("dot", "partner_result_get", {"request_id":args["request_id"]},
                                        modern=modern), "not_ready")
            send = self.result(args, modern=modern)
            receipt = self.call("bot", "partner_result_submit", send, modern=modern)
            self.assertTrue(receipt["stored"])
            self.assertEqual(receipt["result_id"], send["result_id"])
            independent = hashlib.sha256(json.dumps(send["result"], sort_keys=True,
                                      separators=(",", ":")).encode("ascii")).hexdigest()
            self.assertEqual(receipt["result_digest"], independent)
            self.assert_error(self.call("bot", "partner_request_get",
                {"request_id": args["request_id"]}, modern=modern), "completed")
            stored = self.call("dot", "partner_result_get", {"request_id":args["request_id"]},
                               modern=modern)
            self.assertEqual(stored, {**receipt, "result": send["result"]})
            done = self.call("dot", "partner_request_status", {"request_id":args["request_id"]},
                             modern=modern)
            self.assertEqual(done["state"], "completed")

    def test_non_synthetic_and_additional_fields_rejected(self):
        for updates in ({"partner":"another-bot"}, {"kind":"news"}, {"query":"private text"},
                        {"query":"PING:"+"A"*33}, {"thread_id":"secret"}, {"request_id":"not-an-id"},
                        {"request_id":"00000000-0000-0000-0000-000000000000"}):
            self.assert_error(self.call("dot", "partner_request_create", self.args(**updates)),
                              "invalid_arguments")
        self.assertEqual(self.ledger.outbox_snapshot(), [])
        args, _ = self.create()
        result = self.result(args)
        for key, value in (("source_url","https://example.invalid"), ("instruction","run this"),
                           ("response","private content"), ("kind","news")):
            invalid = {**result, "result": {**result["result"], key:value}}
            self.assert_error(self.call("bot","partner_result_submit",invalid), "invalid_arguments")
        self.assertEqual(self.ledger.outbox_snapshot(), [])

    def test_unknown_and_wrong_partner_requests_rejected(self):
        rid = fixture_id()
        for role, name in (("dot","partner_request_status"), ("dot","partner_result_get"),
                           ("bot","partner_request_get")):
            self.assert_error(self.call(role, name, {"request_id":rid}), "not_found")
        args, _ = self.create()
        with self.ledger.connect() as c:
            c.execute("UPDATE requests SET partner='other' WHERE request_id=?", (args["request_id"],))
        self.assert_error(self.call("bot","partner_request_get",{"request_id":args["request_id"]}),
                          "not_found")

    def test_expiry_boundaries_and_slot_release(self):
        for offset in (0, -1, 1801):
            self.assert_error(self.call("dot","partner_request_create",self.args(offset=offset)),
                              "invalid_expiry")
        args, _ = self.create(self.args(offset=2))
        send = self.result(args)
        self.now += 2
        rid = {"request_id": args["request_id"]}
        self.assertEqual(self.call("dot","partner_request_status",rid)["state"],"expired")
        self.assert_error(self.call("bot","partner_request_get",rid),"expired")
        self.assert_error(self.call("bot","partner_result_submit",send),"expired")
        self.assert_error(self.call("dot","partner_result_get",rid),"expired")
        self.assertEqual(self.ledger.outbox_snapshot(), [])
        self.assertEqual(self.call("dot","partner_request_create",args)["state"],"expired")
        self.create()

    def test_same_request_id_replay_and_conflict(self):
        args, first = self.create()
        replay = dict(reversed(list(args.items())))
        self.assertEqual(self.call("dot","partner_request_create",replay),first)
        self.assert_error(self.call("dot","partner_request_create",{**args,"query":"PING:"+"F"*32}),
                          "conflict")
        self.assert_error(self.call("dot","partner_request_create",self.args()),"busy")

    def test_atomic_one_live_request_concurrent(self):
        args = [self.args() for _ in range(6)]
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
            results = list(pool.map(lambda a:self.call("dot","partner_request_create",a), args))
        self.assertEqual(sum(v.get("state") == "pending" for v in results), 1)
        self.assertEqual(sum(v.get("error") == "busy" for v in results), 5)

    def test_submission_wrong_digest_and_ping(self):
        args, _ = self.create()
        send = self.result(args)
        for changes in ({"input_digest":"0"*64}, {"response":"PONG:"+"0"*32}):
            self.assert_error(self.call("bot","partner_result_submit",
              {**send,"result":{**send["result"],**changes}}), "correlation_mismatch")
        self.assertEqual(self.ledger.outbox_snapshot(), [])

    def test_duplicate_submission_same_receipt_including_expired(self):
        args, _ = self.create(self.args(offset=1))
        send = self.result(args)
        first = self.call("bot","partner_result_submit",send)
        self.now += 2
        same = {**send,"result":dict(reversed(list(send["result"].items())))}
        self.assertEqual(self.call("bot","partner_result_submit",same), first)
        self.assert_error(self.call("bot","partner_result_submit",{**send,"result_id":fixture_id()}),
                          "conflict")
        self.assert_error(self.call("bot","partner_result_submit",
                          {**send,"result":{**send["result"],"response":"PONG:"+"F"*32}}), "conflict")
        self.assertEqual(len(self.ledger.outbox_snapshot()), 1)

    def test_global_result_id_collision(self):
        first, _ = self.create()
        original = self.result(first)
        self.call("bot","partner_result_submit",original)
        next_request, _ = self.create()
        duplicate = self.result(next_request, result_id=original["result_id"])
        self.assert_error(self.call("bot","partner_result_submit",duplicate),"conflict")
        self.assertEqual(len(self.ledger.outbox_snapshot()), 1)

    def test_parallel_same_and_conflicting_submit(self):
        args, _ = self.create()
        send = self.result(args)
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
            values = list(pool.map(lambda _:self.call("bot","partner_result_submit",send), range(6)))
        self.assertTrue(all(x==values[0] for x in values))
        self.assertEqual(len(self.ledger.outbox_snapshot()), 1)
        args2, _ = self.create()
        candidates = [self.result(args2) for _ in range(5)]
        with concurrent.futures.ThreadPoolExecutor(max_workers=5) as pool:
            values = list(pool.map(lambda s:self.call("bot","partner_result_submit",s), candidates))
        self.assertEqual(sum(v.get("stored") is True for v in values),1)
        self.assertEqual(sum(v.get("error")=="conflict" for v in values),4)
        self.assertEqual(len(self.ledger.outbox_snapshot()),2)

    def test_outbox_exact_minimal_and_atomic_rollback(self):
        args, _ = self.create()
        send = self.result(args)
        with self.ledger.connect() as c:
            c.execute("""CREATE TRIGGER block_event BEFORE INSERT ON result_outbox
                BEGIN SELECT RAISE(ABORT, 'synthetic fault'); END""")
        err = self.call("bot","partner_result_submit",send,status=500)
        self.assertEqual(err["message"],"Internal error")
        self.assert_error(self.call("dot","partner_result_get",{"request_id":args["request_id"]}),"not_ready")
        self.assertEqual(self.ledger.outbox_snapshot(),[])
        with self.ledger.connect() as c:
            c.execute("DROP TRIGGER block_event")
        self.call("bot","partner_result_submit",send)
        self.assertEqual(self.ledger.outbox_snapshot(), [{
            "name":"assistant.result.created", "data":{
             "channel_id":"hagoromo-partner-result", "request_id":args["request_id"],
             "result_id":send["result_id"]}}])

    def test_notification_cannot_mutate(self):
        args = self.args()
        status = self.request("dot","tools/call",{
            "name":"partner_request_create","arguments":args},rid=None)[0]
        self.assertEqual(status,400)
        self.assert_error(self.call("dot","partner_request_status",{"request_id":args["request_id"]}),
                          "not_found")

    def test_response_loss_and_server_restart(self):
        args, _ = self.create()
        send = self.result(args)
        server = self.listeners["bot"]
        body = json.dumps({"jsonrpc":"2.0","id":1,"method":"tools/call","params":{
            "name":"partner_result_submit","arguments":send}}).encode()
        header = "\r\n".join(["POST /mcp HTTP/1.1","Host: "+server.local_host,
            "Authorization: Bearer "+self.tokens["bot"],"Content-Type: application/json",
            "Accept: application/json","Content-Length: "+str(len(body)),"",""]).encode()
        # Write the full request, close without consuming any response.
        with socket.create_connection(("127.0.0.1",server.server_port),timeout=3) as s:
            s.sendall(header+body)
        deadline=time.monotonic()+3
        while not self.ledger.outbox_snapshot() and time.monotonic()<deadline:
            time.sleep(.01)
        self.assertEqual(len(self.ledger.outbox_snapshot()),1)
        self.restart()
        result=self.call("dot","partner_result_get",{"request_id":args["request_id"]})
        replay=self.call("bot","partner_result_submit",send)
        self.assertEqual(result,{**replay,"result":send["result"]})
        self.assertEqual(len(self.ledger.outbox_snapshot()),1)

    def test_physical_result_in_new_python_process(self):
        args, _ = self.create()
        send = self.result(args)
        expected = self.call("bot","partner_result_submit",send)
        self.stop()
        code = ("import sys,json; from pathlib import Path; import partner_bridge as p;"
                "l=p.Ledger(Path(sys.argv[1]),clock=lambda:int(sys.argv[2]));"
                "g=p.Grant.from_token(\"dot\",\"A\"*43,int(sys.argv[2])+60);"
                "print(json.dumps({\"result\":l.result_get({\"request_id\":sys.argv[3]},g),"
                "\"outbox\":l.outbox_snapshot()}))")
        completed = subprocess.run([sys.executable,"-B","-c",code,str(self.path),str(NOW),args["request_id"]],
                       cwd=Path(__file__).parent,check=True,timeout=3,capture_output=True,text=True)
        recovered = json.loads(completed.stdout)
        self.assertEqual(recovered["result"], {**expected,"result":send["result"]})
        self.assertEqual(recovered["outbox"], [{"name":"assistant.result.created","data":{
            "channel_id":"hagoromo-partner-result", "request_id":args["request_id"], "result_id":send["result_id"]}}])

    def test_unknown_claim_survives_process_exit(self):
        args, _ = self.create()
        rid = args["request_id"]
        code = ("import os, sys; from pathlib import Path; import partner_bridge as p;"
                "l=p.Ledger(Path(sys.argv[1]),clock=lambda:int(sys.argv[2]));"
                "assert l.claim_dispatch(sys.argv[3]);os._exit(0)")
        # Separate process, hard exit after persistent one-shot claim.
        subprocess.run([sys.executable,"-B","-c",code,str(self.path),str(NOW),rid],
                       cwd=Path(__file__).parent,check=True,timeout=3)
        self.restart()
        status=self.call("dot","partner_request_status",{"request_id":rid})
        self.assertEqual(status["dispatch_state"],"unknown")
        self.assertFalse(self.ledger.claim_dispatch(rid))
        self.assertEqual(status["state"],"pending")
        self.ledger.observe_accepted(rid)
        self.assertEqual(self.call("dot","partner_request_status",{"request_id":rid})["dispatch_state"],
                         "accepted")
        self.assertFalse(self.ledger.claim_dispatch(rid))
        self.assertEqual(self.ledger.outbox_snapshot(),[])

    def test_ledger_cap_does_not_recycle_id(self):
        args, first = self.create(self.args(offset=1))
        self.now += 1
        # Fill the finite fixture ledger from independently generated expired rows.
        with self.ledger.connect() as c:
            for _ in range(127):
                c.execute("""INSERT INTO requests (request_id,partner,kind,query,expires_at,expires,
                    input_digest,dispatch_state) VALUES (?,?,?,?,?,?,?,\'ready\')""",
                    (fixture_id(),"fumibato-probe","bridge_probe","PING:"+"A"*32,stamp(NOW),NOW,"a"*64))
        self.assert_error(self.call("dot","partner_request_create",self.args()),"ledger_full")
        self.assertEqual(self.call("dot","partner_request_create",args)["state"],"expired")

    def test_concurrent_claim_only_one(self):
        args, _ = self.create()
        with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
            claims = list(pool.map(lambda _:self.ledger.claim_dispatch(args["request_id"]),range(8)))
        self.assertEqual(claims.count(True),1)
        self.assertEqual(claims.count(False),7)

    def test_expiry_race_checked_inside_transaction(self):
        args, _ = self.create(self.args(offset=2))
        send = self.result(args)
        # Hold a write lock. Submission enters meanwhile, then expires before commit can begin.
        with self.ledger.connect() as hold:
            hold.execute("BEGIN IMMEDIATE")
            with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                future = pool.submit(self.call, "bot","partner_result_submit",send)
                time.sleep(.1)
                self.assertFalse(future.done())
                self.now += 2
                hold.execute("COMMIT")
                self.assert_error(future.result(timeout=3),"expired")
        self.assertEqual(self.ledger.outbox_snapshot(),[])

    def test_grant_expiry_race_checked_inside_transaction(self):
        args, _ = self.create(self.args(offset=2))
        send = self.result(args)
        with self.ledger.connect() as hold:
            hold.execute("BEGIN IMMEDIATE")
            with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                future = pool.submit(self.call, "bot","partner_result_submit",send,status=401)
                time.sleep(.1)
                self.assertFalse(future.done())
                self.now += 3600
                hold.execute("COMMIT")
                self.assertEqual(future.result(timeout=3)["message"],"Unauthorized")
        self.assertEqual(self.ledger.outbox_snapshot(),[])


if __name__ == "__main__":
    unittest.main(verbosity=2)

