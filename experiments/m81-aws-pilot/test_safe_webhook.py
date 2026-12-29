"""HTTPS test fixture mapped to loopback by injection; never dials public IP."""
import json,ssl,socket,subprocess,tempfile,threading,time,unittest
from http.server import BaseHTTPRequestHandler,ThreadingHTTPServer
from pathlib import Path
from safe_webhook import SafeWebhook,WebhookError
HOST='callback.fixture.example'; URL='https://'+HOST+'/fixture'
HEADERS={'Content-Type':'application/json','webhook-id':'fixture','webhook-timestamp':'1','webhook-signature':'v1,fixture','X-MCP-Subscription-Id':'fixture'}
class LocalHTTPS(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp=tempfile.TemporaryDirectory();cls.addClassCleanup(cls.tmp.cleanup);p=Path(cls.tmp.name);key=p/'key.pem';cert=p/'cert.pem'
        subprocess.run(['openssl','req','-x509','-newkey','rsa:2048','-nodes','-keyout',str(key),'-out',str(cert),'-days','1','-subj','/CN='+HOST,'-addext','subjectAltName=DNS:'+HOST],check=True,capture_output=True)
        cls.ctx=ssl.create_default_context(cafile=str(cert));ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER);ctx.load_cert_chain(cert,key)
        cls.observed=[];cls.sni=[];ctx.set_servername_callback(lambda sock,name,context:cls.sni.append(name))
        class Handler(BaseHTTPRequestHandler):
            def log_message(self,*args):pass
            def do_POST(self):
                body=self.rfile.read(int(self.headers['Content-Length']));cls.observed.append((self.path,self.headers['Host'],body))
                if self.path=='/redirect':self.send_response(302);self.send_header('Location','https://other.example/');self.end_headers();return
                payload=b'x'*3000 if self.path=='/large' else body;self.send_response(200);self.send_header('Content-Length',str(len(payload)));self.end_headers();self.wfile.write(payload)
        cls.server=ThreadingHTTPServer(('127.0.0.1',0),Handler);cls.server.socket=ctx.wrap_socket(cls.server.socket,server_side=True);cls.addClassCleanup(cls.server.server_close)
        cls.thread=threading.Thread(target=cls.server.serve_forever,daemon=True);cls.thread.start();cls.addClassCleanup(cls.server.shutdown)
    def setUp(self):self.dials=[];self.observed.clear();self.sni.clear()
    def dial(self,address,timeout):self.dials.append(address);return socket.create_connection(('127.0.0.1',self.server.server_port),timeout)
    def transport(self,answers=('8.8.8.8',),host=HOST):return SafeWebhook(host,resolver=lambda h:answers,dial=self.dial,context=self.ctx)
    def test_real_tls_hostname_body_and_echo(self):
        r=self.transport().post(URL,b'{"challenge":"fixture"}',HEADERS,read_limit=100,not_after=int(time.time())+15)
        self.assertEqual((r.status,r.body),(200,b'{"challenge":"fixture"}'));self.assertEqual(self.sni,[HOST]);self.assertEqual(self.dials,['8.8.8.8']);self.assertEqual(self.observed,[('/fixture',HOST+':443',b'{"challenge":"fixture"}')])
    def test_destination_negative_cases(self):
        for bad in ['127.0.0.1','169.254.169.254','::1','::ffff:127.0.0.1','100.64.0.1','192.0.2.1','224.0.0.1','64:ff9b::a00:1']:
            with self.assertRaises(WebhookError):self.transport(('8.8.8.8',bad)).post(URL,b'{}',HEADERS)
        for url in ['http://'+HOST+'/','https://user@'+HOST+'/','https://'+HOST+':444/','https://'+HOST+'/#fragment','https://other.example/']:
            with self.assertRaises(WebhookError):self.transport().post(url,b'{}',HEADERS)
        with self.assertRaises(WebhookError):self.transport().post(URL,b'{}',HEADERS,not_after=int(time.time())-1)
        self.assertEqual(self.dials,[])
    def test_redirect_tls_mismatch_and_limit(self):
        with self.assertRaises(WebhookError) as e:self.transport().post('https://'+HOST+'/redirect',b'{}',HEADERS)
        self.assertEqual(e.exception.reason,'redirect');self.assertEqual(len(self.observed),1)
        with self.assertRaises(WebhookError) as e:self.transport(host='wrong.fixture.example').post('https://wrong.fixture.example/',b'{}',HEADERS)
        self.assertEqual(e.exception.reason,'tls_verification_failed');self.assertEqual(len(self.observed),1)
        with self.assertRaises(WebhookError) as e:self.transport().post('https://'+HOST+'/large',b'{}',HEADERS,read_limit=100)
        self.assertEqual(e.exception.reason,'response_too_large')
