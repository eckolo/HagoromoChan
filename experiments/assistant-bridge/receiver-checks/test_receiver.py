"""C candidate: real SDK processes, separate ports, physical SQLite, mock local HTTPS."""
import concurrent.futures
import contextlib
import datetime as dt
import hashlib
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import ssl
import subprocess
import tempfile
import threading
import time
import unittest
import uuid

DOTNET = os.environ.get("DOTNET_EXE", "dotnet")
DLL = Path(__file__).resolve().parent / "bin/Release/net10.0/PartnerBridge.Checks.dll"
EXPECT = {"bot": {"partner_request_get": True, "partner_result_submit": False},
          "dot": {"partner_request_create": False, "partner_request_status": True,
                  "partner_result_get": True}}
META_VERSION = "io.modelcontextprotocol/protocolVersion"
META_CAPABILITIES = "io.modelcontextprotocol/clientCapabilities"


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def stamp(offset=1000):
    return (dt.datetime.now(dt.timezone.utc)+dt.timedelta(seconds=offset)).strftime("%Y-%m-%dT%H:%M:%SZ")


def decode(body, media):
    if not body:
        return None
    if media.startswith("text/event-stream"):
        messages = [json.loads(line[6:]) for line in body.decode().splitlines() if line.startswith("data: ")]
        assert len(messages) == 1, messages
        return messages[0]
    return json.loads(body)


class Probe:
    def __init__(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.tokens = {k: secrets.token_hex(32) for k in EXPECT}
        self.ports = {}
        self.process = {}
        self.logs = []
        try:
            for role in EXPECT:
                self.command("rotate", role, inp=self.tokens[role]+"\n")
                self.start(role)
        except:
            self.close()
            raise

    def command(self, verb, role, *more, inp=None, check=True):
        return subprocess.run([DOTNET, str(DLL), verb, role, str(self.root), *map(str,more)],
                              input=inp,text=True,capture_output=True,timeout=10,check=check)

    def start(self, role):
        port = free_port()
        self.ports[role] = port
        p = subprocess.Popen([DOTNET, str(DLL), "run", role, str(self.root), str(port)],
                             stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        self.process[role] = p
        for _ in range(100):
            if p.poll() is not None:
                raise AssertionError("process failed: "+p.stderr.read())
            try:
                with socket.create_connection(("127.0.0.1",port),.1):
                    return
            except OSError:
                time.sleep(.05)
        raise AssertionError("process not ready")

    def stop(self, role):
        p = self.process.pop(role)
        if p.poll() is None:
            p.terminate()
        self.logs.append(p.communicate(timeout=10))

    def wait_exit(self, role):
        p = self.process[role]
        p.wait(timeout=5)
        assert p.returncode == 0, p.returncode
        self.stop(role)

    def close(self):
        for role in list(self.process):
            self.stop(role)
        self.temp.cleanup()

    def http(self, role, raw, *, token="default", method="POST", path="/mcp", extra=None, tls=None):
        port = self.ports[role] if tls is None else tls[0]
        headers = {"Host": f"127.0.0.1:{port}", "Accept":"application/json, text/event-stream",
                   "Content-Type":"application/json"}
        if token=="default":
            token=self.tokens[role]
        if token is not None:
            headers["Authorization"]="Bearer "+token
        if extra:
            headers.update(extra)
        conn=(http.client.HTTPConnection("127.0.0.1",port,timeout=5) if tls is None else
              http.client.HTTPSConnection("127.0.0.1",port,context=tls[1],timeout=5))
        try:
            conn.request(method,path,raw,headers)
            res=conn.getresponse();body=res.read();media=res.getheader("Content-Type") or ""
            return res.status,dict(res.getheaders()),decode(body,media)
        finally:
            conn.close()

    def rpc(self, role, method, params=None, *, modern=False, rid=17, extra=None, **kwargs):
        params=dict(params or {}); h={}
        if modern:
            params["_meta"]={META_VERSION:"2026-07-28",META_CAPABILITIES:{}}
            h={"MCP-Protocol-Version":"2026-07-28","Mcp-Method":method}
            if method=="tools/call":h["Mcp-Name"]=params["name"]
        elif method!="initialize":
            h={"MCP-Protocol-Version":"2025-11-25"}
        h.update(extra or {})
        obj={"jsonrpc":"2.0","method":method,"params":params}
        if rid is not None:obj["id"]=rid
        return self.http(role,json.dumps(obj).encode(),extra=h,**kwargs)


class TestReceiver(unittest.TestCase):
    def setUp(self):
        self.p=Probe();self.addCleanup(self.p.close)

    def call(self,role,tool,args,*,modern=False,**kwargs):
        status,_,reply=self.p.rpc(role,"tools/call",{"name":tool,"arguments":args},modern=modern,**kwargs)
        self.assertEqual(status,200,reply);self.assertEqual(reply["id"],17)
        result=reply["result"]
        self.assertEqual(json.loads(result["content"][0]["text"]),result["structuredContent"])
        if modern:self.assertEqual(result["resultType"],"complete")
        return result["structuredContent"]

    def args(self, offset=1000):
        return {"request_id":str(uuid.uuid4()),"partner":"fumibato-probe","kind":"bridge_probe",
                "query":"PING:"+secrets.token_hex(16).upper(),"expires_at":stamp(offset)}

    def create(self, args=None, **kwargs):
        args=args or self.args()
        state=self.call("dot","partner_request_create",args,**kwargs)
        self.assertEqual(state["state"],"pending")
        digest=hashlib.sha256(json.dumps(args,sort_keys=True,separators=(",",":")).encode()).hexdigest()
        self.assertEqual(state["input_digest"],digest)
        return args,state

    def submission(self,args,**kwargs):
        value=self.call("bot","partner_request_get",{"request_id":args["request_id"]},**kwargs)
        self.assertEqual(set(value),set(args)|{"input_digest"});self.assertEqual({k:value[k] for k in args},args)
        return {"request_id":args["request_id"],"result_id":str(uuid.uuid4()),"result":{
            "kind":"bridge_probe","input_digest":value["input_digest"],"response":"PONG:"+args["query"][5:]}}

    def test_discovery_both_roles_both_eras(self):
        for role in EXPECT:
            for legacy in ("2025-03-26","2025-06-18","2025-11-25"):
                code,headers,r=self.p.rpc(role,"initialize",{"protocolVersion":legacy,"capabilities":{},
                    "clientInfo":{"name":"test","version":"1"}})
                self.assertEqual(code,200,r);self.assertEqual(r["result"]["protocolVersion"],legacy)
                self.assertNotIn("Mcp-Session-Id",headers)
                self.assertEqual(set(r["result"]["capabilities"]),{"tools","logging"})
                self.assertEqual(self.p.rpc(role,"logging/setLevel",{"level":"error"},
                                            extra={"MCP-Protocol-Version":legacy})[0],200)
                self.assertEqual(self.p.rpc(role,"notifications/initialized",rid=None,extra={"MCP-Protocol-Version":legacy})[0],202)
            code,headers,r=self.p.rpc(role,"server/discover",modern=True)
            self.assertEqual(code,200);self.assertIn("2026-07-28",r["result"]["supportedVersions"])
            self.assertEqual(set(r["result"]["capabilities"]),{"tools"})
            self.assertEqual(self.p.rpc(role,"logging/setLevel",{"level":"error"},modern=True)[0],405)
            self.assertEqual(r["result"]["resultType"],"complete")
            for modern in (False,True):
                code,_,r=self.p.rpc(role,"tools/list",modern=modern)
                self.assertEqual(code,200);tools=r["result"]["tools"]
                self.assertEqual(len(tools),len(EXPECT[role]))
                self.assertEqual({t["name"]:t["annotations"]["readOnlyHint"] for t in tools},EXPECT[role])
                for t in tools:
                    self.assertNotIn("ledger",t["inputSchema"]["properties"]);self.assertNotIn("context",t["inputSchema"]["properties"])
                    if t["name"]=="partner_result_submit":
                        sub=t["inputSchema"]["properties"]["result"]
                        self.assertEqual(set(sub["properties"]),{"kind","input_digest","response"})

    def test_auth_and_unknown_scope(self):
        for role in EXPECT:
            other="bot" if role=="dot" else "dot"
            self.assertEqual(self.p.rpc(role,"tools/list",token=None)[0],401)
            self.assertEqual(self.p.rpc(role,"tools/list",token=secrets.token_hex(32))[0],401)
            self.assertEqual(self.p.rpc(role,"tools/list",token=self.p.tokens[other])[0],403)
            for tool in set(EXPECT[other])|{"reply","send_message","get_context","claim_dispatch"}:
                self.assertEqual(self.p.rpc(role,"tools/call",{"name":tool,"arguments":{}},modern=True)[0],403)
            for method in ("resources/list","events/list","prompts/list"):
                self.assertEqual(self.p.rpc(role,method)[0],405)

    def test_http_route_boundary(self):
        for role in EXPECT:
            for path in ("/api","/api/messages","/health","/","/mcp/","/mcp?x=1","/%6dcp","/sse","/message","/events"):
                self.assertEqual(self.p.http(role,b"{}",path=path)[0],404,path)
            for method in ("GET","DELETE","PUT","OPTIONS","HEAD"):
                self.assertEqual(self.p.http(role,None,method=method)[0],405)
            self.assertEqual(self.p.rpc(role,"tools/list",extra={"Host":"evil.invalid"})[0],403)
            self.assertEqual(self.p.rpc(role,"tools/list",extra={"Origin":"https://evil.invalid"})[0],403)
            self.assertEqual(self.p.rpc(role,"tools/list",extra={"Mcp-Session-Id":"test"})[0],400)

    def test_unsupported_and_invalid_messages_fail_closed(self):
        for raw in (b"[]",b"{",b'{"jsonrpc":"2.0","jsonrpc":"2.0","method":"tools/list"}',
                    b'{"jsonrpc":"2.0","id":1.1,"method":"tools/list"}',b"\xff"):
            self.assertEqual(self.p.http("dot",raw)[0],400)
        self.assertEqual(self.p.http("dot",b" "*8193)[0],413)
        self.assertEqual(self.p.rpc("dot","tools/list",extra={"Content-Type":"text/plain"})[0],415)
        self.assertEqual(self.p.rpc("dot","tools/list",extra={"MCP-Protocol-Version":"2099-01-01"})[0],400)
        self.assertEqual(self.p.rpc("dot","tools/list",modern=True,extra={"Mcp-Method":"ping"})[0],400)
        args=self.args()
        self.assertEqual(self.p.rpc("dot","tools/call",{"name":"partner_request_create","arguments":args},rid=None)[0],400)
        self.assertEqual(self.call("dot","partner_request_status",{"request_id":args["request_id"]}),{"error":"not_found"})

    def test_actual_sdk_roundtrip_and_digest_both_eras(self):
        for modern in (False,True):
            args,_=self.create(modern=modern)
            submit=self.submission(args,modern=modern)
            receipt=self.call("bot","partner_result_submit",submit,modern=modern)
            expected=hashlib.sha256(json.dumps(submit["result"],sort_keys=True,separators=(",",":")).encode()).hexdigest()
            self.assertEqual(receipt["result_digest"],expected)
            self.assertEqual(self.call("dot","partner_result_get",{"request_id":args["request_id"]},modern=modern),{**receipt,"result":submit["result"]})
            self.assertEqual(self.call("bot","partner_request_get",{"request_id":args["request_id"]},modern=modern),{"error":"completed"})
            self.assertEqual(self.call("bot","partner_result_submit",submit,modern=modern),receipt)

    def test_correlation_conflict_and_non_synthetic(self):
        args,_=self.create()
        submit=self.submission(args)
        for field,value in (("input_digest","0"*64),("response","PONG:"+"F"*32)):
            self.assertEqual(self.call("bot","partner_result_submit",{**submit,"result":{**submit["result"],field:value}}),{"error":"correlation_mismatch"})
        self.assertEqual(self.p.rpc("bot","tools/call",{"name":"partner_result_submit",
            "arguments":{**submit,"result":{**submit["result"],"url":"https://example.invalid"}}})[0],400)
        self.assertEqual(self.call("dot","partner_request_create",{**args,"query":"arbitrary message"}),{"error":"invalid_arguments"})
        self.assertEqual(self.call("dot","partner_request_create",self.args()),{"error":"busy"})

    def test_atomic_parallel_submit(self):
        args,_=self.create()
        submit=self.submission(args)
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as ex:
            results=list(ex.map(lambda _:self.call("bot","partner_result_submit",submit),range(4)))
        self.assertTrue(all(item==results[0] for item in results));self.assertTrue(results[0]["stored"])
        self.assertEqual(self.call("bot","partner_result_submit",{**submit,"result_id":str(uuid.uuid4())}),{"error":"conflict"})
        with sqlite3.connect(self.p.root/"partner.sqlite") as db:
            event=db.execute("SELECT event_name,data FROM outbox").fetchall()
        self.assertEqual([(n,json.loads(v)) for n,v in event],[("assistant.result.created",{
            "channel_id":"hagoromo-partner-result","request_id":args["request_id"],"result_id":submit["result_id"]})])

    def test_rollback_and_restart(self):
        args,_=self.create()
        submit=self.submission(args)
        with sqlite3.connect(self.p.root/"partner.sqlite") as db:
            db.execute("CREATE TRIGGER fail_outbox BEFORE INSERT ON outbox BEGIN SELECT RAISE(ABORT,'fault'); END")
        self.assertEqual(self.call("bot","partner_result_submit",submit),{"error":"internal_error"})
        self.assertEqual(self.call("dot","partner_result_get",{"request_id":args["request_id"]}),{"error":"not_ready"})
        with sqlite3.connect(self.p.root/"partner.sqlite") as db:db.execute("DROP TRIGGER fail_outbox")
        receipt=self.call("bot","partner_result_submit",submit)
        self.p.stop("bot");self.p.stop("dot");self.p.start("bot");self.p.start("dot")
        self.assertEqual(self.call("bot","partner_result_submit",submit),receipt)
        self.assertEqual(self.call("dot","partner_result_get",{"request_id":args["request_id"]}),{**receipt,"result":submit["result"]})

    def test_claim_prevents_resend_after_process_restart(self):
        args,_=self.create()
        rid=args["request_id"]
        self.assertEqual(self.p.command("claim","dot",rid).stdout.strip(),"claimed")
        self.p.stop("dot");self.p.start("dot")
        self.assertEqual(self.p.command("claim","dot",rid).stdout.strip(),"not_claimed")
        status=self.call("dot","partner_request_status",{"request_id":rid})
        self.assertEqual((status["state"],status["dispatch_state"]),("pending","unknown"))

    def test_rotate_revoke_process_and_key_reuse(self):
        old=self.p.tokens["bot"];new=secrets.token_hex(32)
        self.p.command("rotate","bot",inp=new+"\n");self.p.wait_exit("bot")
        self.assertIsNone(self.p.process["dot"].poll())
        self.p.tokens["bot"]=new;self.p.start("bot")
        self.assertEqual(self.p.rpc("bot","tools/list",token=old)[0],401)
        self.assertEqual(self.p.rpc("bot","tools/list")[0],200)
        self.assertNotEqual(self.p.command("rotate","dot",inp=new+"\n",check=False).returncode,0)
        self.assertNotEqual(self.p.command("rotate","bot",inp=old+"\n",check=False).returncode,0)
        self.p.command("stop","bot");self.p.wait_exit("bot")
        self.assertFalse(json.loads(self.p.command("status","bot").stdout)["enabled"])
        self.assertEqual(self.p.rpc("dot","tools/list")[0],200)

    def test_expiry_process_and_database_permissions(self):
        self.assertEqual(self.p.root.stat().st_mode & 0o777,0o700)
        db=self.p.root/"partner.sqlite"
        self.assertEqual(db.stat().st_mode & 0o777,0o600)
        with sqlite3.connect(db) as c:
            self.assertTrue(all(len(row[0])==32 for row in c.execute("SELECT hash FROM grants")))
            c.execute("UPDATE grants SET expires=? WHERE role='bot'",(int(time.time())-1,))
        self.p.wait_exit("bot")
        self.assertEqual(self.p.rpc("dot","tools/list")[0],200)
        self.p.stop("dot")
        for token in self.p.tokens.values():self.assertNotIn(token.encode(),db.read_bytes())
        db.chmod(0o644)
        self.assertNotEqual(self.p.command("status","dot",check=False).returncode,0)
        db.chmod(0o600)

    def test_separate_role_lock(self):
        p=self.p.command("run","bot",free_port(),check=False)
        self.assertNotEqual(p.returncode,0)
        self.assertEqual(self.p.rpc("bot","tools/list")[0],200)
        self.assertEqual(self.p.rpc("dot","tools/list")[0],200)

    def test_tls_mock_boundary_only_bot(self):
        # Mock of a TLS terminator, no public provider. Exact destination is fixed.
        with tempfile.TemporaryDirectory() as tmp:
            cert=Path(tmp)/"cert.pem";key=Path(tmp)/"key.pem"
            subprocess.run(["openssl","req","-x509","-newkey","rsa:2048","-nodes","-days","1",
                "-keyout",str(key),"-out",str(cert),"-subj","/CN=127.0.0.1","-addext","subjectAltName=IP:127.0.0.1"],
                stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,check=True,timeout=5)
            backend=self.p.ports["bot"]
            class Proxy(BaseHTTPRequestHandler):
                def log_message(self,*_):pass
                def respond(self,status,body=b"",ctype="application/json"):
                    self.send_response(status);self.send_header("Content-Length",str(len(body)))
                    self.send_header("Content-Type",ctype);self.end_headers()
                    if self.command!="HEAD":self.wfile.write(body)
                def do_POST(self):
                    if self.path!="/mcp":self.respond(404,b'{"error":"not_found"}');return
                    if self.headers.get("Host")!=f"127.0.0.1:{self.server.server_port}":
                        self.respond(403,b'{"error":"host"}');return
                    if any(self.headers.get_all(name) for name in ("Origin","Mcp-Session-Id","Last-Event-ID","Content-Encoding")):
                        self.respond(403,b'{"error":"forbidden_header"}');return
                    if any(len(self.headers.get_all(name,[]))>1 for name in ("Host","Authorization","Accept","Content-Type","Mcp-Method","Mcp-Name","MCP-Protocol-Version")):
                        self.respond(400,b'{"error":"duplicate_header"}');return
                    n=int(self.headers.get("Content-Length","0"))
                    if n<=0 or n>8192:self.respond(413,b'{"error":"size"}');return
                    allowed=("authorization","accept","content-type","mcp-protocol-version","mcp-method","mcp-name")
                    h={k:v for k,v in self.headers.items() if k.lower() in allowed}
                    h["Host"]=f"127.0.0.1:{backend}"
                    conn=http.client.HTTPConnection("127.0.0.1",backend,timeout=4)
                    try:
                        conn.request("POST","/mcp",self.rfile.read(n),h);r=conn.getresponse()
                        self.respond(r.status,r.read(),r.getheader("Content-Type") or "application/json")
                    finally:conn.close()
                def do_GET(self):self.respond(405,b'{"error":"method"}')
            proxy=ThreadingHTTPServer(("127.0.0.1",0),Proxy)
            context=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER);context.load_cert_chain(cert,key)
            proxy.socket=context.wrap_socket(proxy.socket,server_side=True)
            thread=threading.Thread(target=proxy.serve_forever,kwargs={"poll_interval":.02});thread.start()
            try:
                client=ssl.create_default_context(cafile=str(cert))
                tls=(proxy.server_port,client)
                code,_,r=self.p.rpc("bot","tools/list",modern=True,tls=tls)
                self.assertEqual(code,200);self.assertEqual({t["name"] for t in r["result"]["tools"]},set(EXPECT["bot"]))
                self.assertEqual(self.p.rpc("bot","tools/list",token=self.p.tokens["dot"],tls=tls)[0],403)
                self.assertEqual(self.p.rpc("bot","tools/list",tls=tls,path="/api/messages")[0],404)
                self.assertEqual(self.p.rpc("bot","tools/list",tls=tls,extra={"Host":"evil.invalid"})[0],403)
                self.assertEqual(self.p.rpc("bot","tools/list",tls=tls,extra={"Origin":"https://evil.invalid"})[0],403)
                args,_=self.create();submission=self.submission(args,modern=True,tls=tls)
                self.assertTrue(self.call("bot","partner_result_submit",submission,modern=True,tls=tls)["stored"])
                self.assertEqual(self.call("dot","partner_result_get",{"request_id":args["request_id"]})["result"],submission["result"])
                with self.assertRaises(ssl.SSLCertVerificationError):
                    self.p.rpc("bot","tools/list",tls=(proxy.server_port,ssl.create_default_context()))
            finally:proxy.shutdown();proxy.server_close();thread.join(3)

    def test_local_owner_prepare_read_without_remote_dot_registration(self):
        self.p.command("stop","dot");self.p.wait_exit("dot")
        prepared=json.loads(self.p.command("probe-prepare","dot").stdout)
        args={k:prepared[k] for k in ("request_id","partner","kind","query","expires_at")}
        self.assertEqual(prepared["state"]["state"],"pending")
        self.assertEqual(self.p.command("probe-prepare","dot",check=False).returncode,1)
        self.assertEqual(json.loads(self.p.command("probe-read","dot",args["request_id"]).stdout)["result"],None)
        submit=self.submission(args,modern=True)
        receipt=self.call("bot","partner_result_submit",submit,modern=True)
        read=json.loads(self.p.command("probe-read","dot",args["request_id"]).stdout)
        self.assertEqual(read["result"]["body"],submit["result"])
        self.assertEqual(read["result"]["result_digest"],receipt["result_digest"])
        self.assertEqual(read["result_outbox"],{"name":"assistant.result.created","data":{"channel_id":"hagoromo-partner-result","request_id":args["request_id"],"result_id":submit["result_id"]}})
        self.assertNotIn("token",str(prepared).lower())

    def test_sdk_json_only_offer_observation(self):
        code, headers, result = self.p.rpc("bot","tools/list",modern=True,
                                           extra={"Accept":"application/json"})
        # SDK behavior is a compatibility observation, not permission to broaden auth.
        print(f"JSON_ONLY_OFFER http={code} media={headers.get('Content-Type','none').split(';')[0]}")
        self.assertIn(code,(200,406))
        if code==200:
            self.assertEqual({x["name"] for x in result["result"]["tools"]},set(EXPECT["bot"]))

    def test_logging_is_sanitized(self):
        args,_=self.create();self.submission(args)
        self.p.stop("bot");self.p.stop("dot")
        content="\n".join(x+y for x,y in self.p.logs)
        for forbidden in (args["request_id"],args["query"],*self.p.tokens.values()):
            self.assertNotIn(forbidden,content)
        self.assertIn("role=bot method=tools/call",content)


class TestOneShotSelfTest(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory();self.addCleanup(self.tmp.cleanup)
        self.root=Path(self.tmp.name)
        self.port=free_port()
        self.dot=free_port()
        while self.dot==self.port:self.dot=free_port()
        self.run_cmd("status","bot",check=True)
        self.db=self.root/"partner.sqlite"
        self.before=self.db.read_bytes()

    def run_cmd(self,verb,role,*args,inp=None,check=False):
        return subprocess.run([DOTNET,str(DLL),verb,role,str(self.root),*map(str,args)],
            input=inp,text=True,capture_output=True,timeout=20,check=check)

    def invoke(self,verb="self-test",check=False):
        return self.run_cmd(verb,"bot",self.port,self.dot,check=check)

    def assert_closed(self):
        for port in (self.port,self.dot):
            with self.assertRaises(OSError):
                with socket.create_connection(("127.0.0.1",port),.15):
                    self.fail("listener left running")

    def assert_no_trial(self):
        self.assertEqual(list(self.root.glob("self-test-*")),[])
        self.assert_closed()

    def test_one_shot_own_internal_grants_and_no_secret_output(self):
        r=self.invoke(check=True)
        output=json.loads(r.stdout.strip().splitlines()[-1])
        self.assertEqual(output,{"status":"passed","bot_port":self.port,"dot_port":self.dot,
            "private_storage_verified":True,"only_bot_listener":True,"unauthorized_http":401,
            "authorized_discovery":200,"authorized_tools":2,"cross_role_denied":True,
            "result_matched":True,"outbox_matched":True,"trial_grants_revoked":True,
            "listeners_stopped":True,"trial_files_removed":True,"production_database_unchanged":True})
        self.assertNotRegex(r.stdout+r.stderr,r"(?i)\b(?:bearer |PING:|PONG:|[a-f0-9]{64}\b)")
        self.assertEqual(self.db.read_bytes(),self.before)
        with sqlite3.connect(self.db) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM grants").fetchone()[0],0)
            self.assertEqual(db.execute("SELECT count(*) FROM requests").fetchone()[0],0)
        self.assert_no_trial()

    def test_refuse_preexisting_valid_grants_both_roles(self):
        for role in EXPECT:
            value=secrets.token_hex(32)
            self.run_cmd("rotate",role,inp=value+"\n",check=True)
            before=self.db.read_bytes()
            r=self.invoke()
            self.assertEqual(r.returncode,1)
            self.assertIn("active_grant",r.stderr)
            self.assertNotIn(value,r.stdout+r.stderr)
            self.assertEqual(self.db.read_bytes(),before)
            self.assert_no_trial()
            self.run_cmd("stop",role,check=True)

    def test_refuse_occupied_port_without_side_effect(self):
        for portname in ("port","dot"):
            with socket.socket() as busy:
                busy.bind(("127.0.0.1",0));busy.listen()
                prior=getattr(self,portname);setattr(self,portname,busy.getsockname()[1])
                try:
                    r=self.invoke()
                    self.assertEqual(r.returncode,1)
                    self.assertIn("probe_port_in_use",r.stderr)
                    self.assertEqual(self.db.read_bytes(),self.before)
                    self.assertEqual(list(self.root.glob("self-test-*")),[])
                finally:setattr(self,portname,prior)
        self.assert_closed()

    def test_timeout_revokes_and_removes_trial_no_real_grant(self):
        r=self.invoke("self-test-timeout")
        self.assertEqual(r.returncode,1)
        self.assertIn("self_test_timeout",r.stderr)
        self.assertEqual(self.db.read_bytes(),self.before)
        self.assert_no_trial()

    def test_forced_exit_only_private_short_trial_no_restart(self):
        p=subprocess.Popen([DOTNET,str(DLL),"self-test-pause","bot",str(self.root),str(self.port),str(self.dot)],
                           stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True)
        try:
            deadline=time.monotonic()+8
            while True:
                if p.poll() is not None: self.fail("self-test died before forced exit")
                try:
                    with socket.create_connection(("127.0.0.1",self.port),.1):
                        break
                except OSError:
                    if time.monotonic()>=deadline:self.fail("test listener did not start")
                    time.sleep(.04)
            p.kill()
            stdout,stderr=p.communicate(timeout=5)
            self.assertIsNotNone(p.returncode)
            self.assertNotRegex(stdout+stderr,r"(?i)\b(?:bearer |PING:|PONG:|[a-f0-9]{64}\b)")
        finally:
            if p.poll() is None:p.kill();p.communicate(timeout=5)
        self.assert_closed()
        self.assertEqual(self.db.read_bytes(),self.before)
        with sqlite3.connect(self.db) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM grants").fetchone()[0],0)
        leftovers=list(self.root.glob("self-test-*"))
        self.assertEqual(len(leftovers),1)
        dead=leftovers[0]/"partner.sqlite"
        stale=dead.read_bytes()
        with sqlite3.connect(dead) as db:
            grants=db.execute("SELECT role,hash,expires FROM grants").fetchall()
        self.assertEqual({x[0] for x in grants},{"bot","dot"})
        self.assertTrue(all(len(x[1])==32 and 0<x[2]-int(time.time())<=75 for x in grants))
        # A new invocation creates a brand-new trial and does not revive or alter old DB.
        retry=self.invoke(check=True)
        self.assertEqual(json.loads(retry.stdout.strip().splitlines()[-1])["status"],"passed")
        self.assertEqual(list(self.root.glob("self-test-*")),leftovers)
        self.assertEqual(dead.read_bytes(),stale)
        self.assertEqual(self.db.read_bytes(),self.before)
        self.assert_closed()



class TestConnectorCredentialPolicy(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory();self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name)
    def command(self,verb,role,*args,inp=None,check=False):
        return subprocess.run([DOTNET,str(DLL),verb,role,str(self.root),*map(str,args)],
                              input=inp,text=True,capture_output=True,timeout=10,check=check)

    def test_clipboard_policy_mock_only(self):
        r=self.command("clipboard-policy","bot",check=True)
        self.assertEqual(json.loads(r.stdout),{"status":"passed","dummy_only":True,
            "marker_before_text":True,"owner_and_sequence_fence":True,
            "failures_no_activation":True,"timeout_and_exception_cleanup":True,
            "confirmed_clear_gate":True,"native_clipboard_used":False})
        self.assertNotIn("public-synthetic-dummy",r.stdout+r.stderr)

    def test_formal_synthetic_grant_short_lifetime_inactive_only(self):
        # Check harness only: fake input, no native clipboard nor real connector.
        self.command("status","bot",check=True)
        secret=secrets.token_hex(32)
        before=int(time.time())
        r=self.command("grant-connector","bot",inp=secret+"\n",check=True)
        self.assertNotIn(secret,r.stdout+r.stderr)
        path=self.root/"partner.sqlite"
        with sqlite3.connect(path) as db:
            role,digest,generation,expires,enabled=db.execute("SELECT * FROM grants").fetchone()
        self.assertEqual((role,len(digest),enabled),("bot",32,1))
        self.assertTrue(before+1800<=expires<=int(time.time())+1800)
        self.assertNotIn(secret.encode(),path.read_bytes())
        state=path.read_bytes()
        alternate=secrets.token_hex(32)
        refusal=self.command("grant-connector","bot",inp=alternate+"\n")
        self.assertEqual(refusal.returncode,1)
        self.assertIn("active_bot_grant",refusal.stderr)
        self.assertEqual(path.read_bytes(),state)
        self.command("stop","bot",check=True)
        self.assertFalse(json.loads(self.command("status","bot",check=True).stdout)["enabled"])
        # Existing manual rotate path remains the independent 2h API.
        self.command("rotate","bot",inp=alternate+"\n",check=True)
        with sqlite3.connect(path) as db:
            role,expiry,enable=db.execute("SELECT role,expires,enabled FROM grants").fetchone()
        self.assertEqual((role,enable),("bot",1))
        self.assertGreaterEqual(expiry,int(time.time())+7198)
        self.command("stop","bot",check=True)


if __name__=="__main__":unittest.main(verbosity=2)

