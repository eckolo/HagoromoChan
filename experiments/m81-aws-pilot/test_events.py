"""Real DynamoDB Local, encrypted fixture only, no actual AWS or callbacks."""
from test_ledger import Engine, START, END, FEED, issue, digest
from event_store import EventStore
from events import EventsService, EventWorker, EventsError, EVENT_NAME, _json
from safe_webhook import HttpResult, WebhookError
from signing import verify
from ledger import Ledger
import base64,json,os,unittest,uuid
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

HOST='callback.fixture.example'; URL='https://'+HOST+'/opaque-test?token=fixture'
KEY='whsec_'+base64.b64encode(b'a'*32).decode(); NEW='whsec_'+base64.b64encode(b'b'*32).decode()
class FixtureProtector:
    def __init__(self): self.aes=AESGCM(AESGCM.generate_key(bit_length=256))
    def encrypt(self,secret,url,context):
        nonce=os.urandom(12);return base64.b64encode(nonce+self.aes.encrypt(nonce,_json([url,secret]).encode(),_json(context).encode())).decode()
    def decrypt(self,value,context):
        data=base64.b64decode(value);return json.loads(self.aes.decrypt(data[:12],data[12:],_json(context).encode()))
class FixtureHTTP:
    allowed_host=HOST
    def __init__(self):self.requests=[];self.codes=[];self.echo=True;self.hook=None
    def post(self,url,body,headers,**kwargs):
        h={k.lower():v for k,v in headers.items()};self.requests.append((url,body,h));p=json.loads(body)
        if p.get('type')=='verification':return HttpResult(200,_json({'challenge':p['challenge'] if self.echo else 'wrong'}).encode())
        if self.hook:self.hook()
        return HttpResult(self.codes.pop(0) if self.codes else 204,b'')
class EventsIntegration(unittest.TestCase):
    @classmethod
    def setUpClass(cls):cls.engine=Engine();cls.addClassCleanup(cls.engine.close);cls.engine.start()
    def setUp(self):
        self.names=['m81-'+uuid.uuid4().hex for _ in range(2)]
        for name in self.names:
            self.engine.client.create_table(TableName=name,BillingMode='PAY_PER_REQUEST',AttributeDefinitions=[{'AttributeName':'pk','AttributeType':'S'},{'AttributeName':'sk','AttributeType':'S'}],KeySchema=[{'AttributeName':'pk','KeyType':'HASH'},{'AttributeName':'sk','KeyType':'RANGE'}]);self.addCleanup(lambda n=name:self.engine.client.delete_table(TableName=n))
        self.t=START+20;self.protector=FixtureProtector();self.http=FixtureHTTP();self.reset_clients()
    def reset_clients(self):
        self.ledger=Ledger(self.engine.client,self.names[0],FEED,START,END)
        self.store=EventStore(self.engine.client,*self.names,FEED,'fixture-actor',START,END)
        self.service=EventsService(self.store,self.protector,self.http,START+1000,clock=lambda:self.t)
        self.worker=EventWorker(self.store,self.protector,self.http,clock=lambda:self.t)
    def subscribe(self,key=KEY,ttl=900000):return self.service.call('events/subscribe',self.params(key,ttl),self.t)
    def params(self,key=KEY,ttl=900000):return {'name':EVENT_NAME,'arguments':{'feed_id':FEED},'delivery':{'mode':'webhook','url':URL,'secret':key},'cursor':None,'ttlMs':ttl}
    def unsubscribe(self):return self.service.call('events/unsubscribe',{'name':EVENT_NAME,'arguments':{'feed_id':FEED},'delivery':{'mode':'webhook','url':URL}},self.t)
    def publish(self):
        item=issue(self.t-START);return self.ledger.publish(item,digest(item),self.t)
    def check_signature(self,r,key):self.assertTrue(verify(r[1],r[2],key,int(r[2]['webhook-timestamp'])))
    def test_catalog_and_encrypted_state_challenge(self):
        self.assertEqual(self.service.call('events/list',{},self.t)['events'][0]['name'],EVENT_NAME)
        self.http.echo=False
        with self.assertRaises(EventsError) as ex:self.subscribe()
        self.assertEqual(ex.exception.code,-32015);self.assertIsNone(self.store.subscription())
        self.t+=11;self.http.echo=True;r=self.subscribe();sub=self.store.subscription()
        self.assertEqual(sub['subscription_id'],r['id']);self.assertEqual(sub['generation'],1);self.assertNotIn(KEY,_json(sub));self.assertNotIn(URL,_json(sub))
        self.check_signature(self.http.requests[-1],KEY);self.assertEqual(r,self.subscribe());self.assertEqual(len(self.http.requests),2)
    def test_fence_retry_body_and_processing_independence(self):
        old=self.publish();self.t+=1;self.subscribe();self.assertEqual(self.store.subscription()['fence'],1)
        self.t+=1;new=self.publish();self.http.codes=[500,204]
        self.assertEqual(self.worker.run_one(),'retry_wait');first=self.http.requests[-1];self.check_signature(first,KEY)
        self.assertEqual(json.loads(first[1])['data']['edition_id'],new['edition_id']);self.assertNotIn(old['edition_id'],first[1].decode())
        self.assertEqual(self.worker.run_one(),'no_pending_event');self.t+=60;self.assertEqual(self.worker.run_one(),'accepted');second=self.http.requests[-1]
        self.assertEqual(first[1],second[1]);self.assertEqual(first[2]['webhook-id'],second[2]['webhook-id']);self.assertNotEqual(first[2]['webhook-timestamp'],second[2]['webhook-timestamp']);self.check_signature(second,KEY)
        self.assertEqual(self.worker.run_one(),'no_pending_event');self.assertEqual(len(self.ledger.pending(self.t)['pending']),2)
    def test_rotation_refresh_no_replay_and_restart(self):
        r=self.subscribe();self.t+=11;self.assertEqual(self.subscribe(NEW)['id'],r['id']);self.assertEqual(self.store.subscription()['generation'],1)
        self.t+=1;self.publish();self.assertEqual(self.worker.run_one(),'accepted');self.check_signature(self.http.requests[-1],KEY);self.check_signature(self.http.requests[-1],NEW)
        self.engine.stop();self.engine.start();self.reset_clients();self.t+=121;self.publish();self.assertEqual(self.worker.run_one(),'accepted')
        self.check_signature(self.http.requests[-1],NEW);self.assertFalse(verify(self.http.requests[-1][1],self.http.requests[-1][2],KEY,self.t));self.assertEqual(self.worker.run_one(),'no_pending_event')
    def test_terminal_revocation_and_generation(self):
        self.subscribe();self.t+=1;self.publish();self.http.codes=[410];self.assertEqual(self.worker.run_one(),'terminal');self.t+=60;self.assertEqual(self.worker.run_one(),'no_pending_event')
        self.t+=1;self.publish();self.http.hook=self.unsubscribe;self.assertEqual(self.worker.run_one(),'stale_unknown');self.http.hook=None
        sub=self.store.subscription();self.assertEqual(sub['state'],'revoked');self.assertNotIn('encrypted_secret',sub);self.assertEqual(self.worker.run_one(),'inactive')
        self.t+=1;self.subscribe();self.assertEqual(self.store.subscription()['generation'],2);self.assertEqual(self.worker.run_one(),'no_pending_event')
    def test_expiry_and_invalid_input(self):
        for p in [dict(self.params(),cursor='unknown'),dict(self.params(),arguments={'feed_id':'other'}),dict(self.params(),delivery={'mode':'webhook','url':'https://other.example/','secret':KEY})]:
            with self.assertRaises(EventsError):self.service.call('events/subscribe',p,self.t)
        self.assertEqual(self.http.requests,[]);self.subscribe(ttl=1000);self.t+=1;self.publish();self.assertEqual(self.worker.run_one(),'inactive')
    def test_concurrent_publication_fence_rejects_stale_commit(self):
        original=self.store.save_subscription
        def raced(*args,**kwargs):self.publish();return original(*args,**kwargs)
        self.store.save_subscription=raced
        with self.assertRaises(EventsError) as e:self.subscribe()
        self.assertEqual(e.exception.code,-32000);self.assertIsNone(self.store.subscription())
        self.store.save_subscription=original;self.t+=11;self.subscribe();self.assertEqual(self.store.subscription()['fence'],1);self.assertEqual(self.worker.run_one(),'no_pending_event')
    def test_authorized_modern_and_legacy_http_entrypoint_real_store(self):
        from dataclasses import replace
        from unittest.mock import patch
        import receiver
        from test_receiver import AN,PUB,modern_event,event,rpc,env
        def invoke(config,request,modern):
            cfg=replace(config,feed=FEED,start=START,end=END)
            e=(modern_event if modern else event)(cfg,request)
            e['requestContext']['authorizer']['jwt']['claims'].update(exp=str(START+1000),iat=str(START),nbf=str(START))
            with patch.dict(os.environ,{**env(cfg),'PILOT_EVENTS_ENABLED':'YES'}),patch('events.EventsService.from_environment',return_value=self.service) as factory,patch('receiver.time.time',return_value=self.t):
                raw=receiver.handler(e,None)
                return json.loads(raw['body']),factory.call_count
        denied,n=invoke(PUB,rpc('events/subscribe',self.params()),True);self.assertEqual(n,0);self.assertIn('error',denied);self.assertIsNone(self.store.subscription())
        result,n=invoke(AN,rpc('events/subscribe',self.params()),True);self.assertEqual(n,1);self.assertEqual(result['result']['id'],self.store.subscription()['subscription_id'])
        result,n=invoke(AN,rpc('events/unsubscribe',{'name':EVENT_NAME,'arguments':{'feed_id':FEED},'delivery':{'mode':'webhook','url':URL}}),False);self.assertEqual(n,1);self.assertEqual(result['result'],{});self.assertEqual(self.store.subscription()['state'],'revoked')
