"""Optional OpenAI MCP Events wire implementation for one synthetic feed.

OFF by default. Only the authenticated analyst endpoint exposes subscription
methods; one active subscription, fixed callback hostname, no replay.
The private scheduled worker is separately enabled in the optional IaC.
"""
from __future__ import annotations
import base64
import datetime as dt
import hashlib
import hmac
import json
import os
import re
import secrets
import time
import uuid
from botocore.config import Config
from botocore.exceptions import BotoCoreError, ClientError
from event_store import EventStore, StoreError
from safe_webhook import SafeWebhook, WebhookError, validate_target
from signing import sign, _key

EVENT_NAME="news.issue.created"
MAX_SUB_SECONDS=1800
VERIFY_CACHE_SECONDS=60
ROTATION_SECONDS=120


class EventsError(Exception):
    def __init__(self, code, message, reason=None):
        super().__init__(message)
        self.code,self.message,self.reason=code,message,reason


def _err():
    return EventsError(-32602,"Invalid event parameters")


def _temporary():
    return EventsError(-32000,"Event operation unavailable; retry")


def _json(value):
    return json.dumps(value,ensure_ascii=True,separators=(",",":"),sort_keys=True,allow_nan=False)


def _decode_response(data):
    def pairs(items):
        result={}
        for k,v in items:
            if k in result:
                raise ValueError()
            result[k]=v
        return result
    return json.loads(data.decode("utf-8"),object_pairs_hook=pairs)


def _stamp(epoch):
    return dt.datetime.fromtimestamp(epoch,dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _actor(issuer,audience,subject,scope):
    return hashlib.sha256(_json([issuer,audience,subject,scope]).encode()).hexdigest()


def _sub_id(actor,url,arguments):
    return "sub_"+hashlib.sha256(_json([actor,url,EVENT_NAME,arguments]).encode()).hexdigest()


def _digest(secret):
    return hashlib.sha256(secret.encode("ascii")).hexdigest()


def _context(store,row,key_version):
    return {"m81_feed":store.feed,"m81_subscription":row["subscription_id"],
            "m81_generation":f"{row['generation']}:{key_version}","m81_actor":store.actor}


def _headers(body,event_id,subscription_id,secret,epoch,previous_secret=None):
    h=sign(body,event_id,epoch,secret)
    if previous_secret is not None:
        prior=sign(body,event_id,epoch,previous_secret)
        h["webhook-signature"] += " "+prior["webhook-signature"]
    return {"Content-Type":"application/json",**h,"X-MCP-Subscription-Id":subscription_id}


class KmsProtector:
    """Analyst role calls encrypt; private worker alone may call decrypt."""
    def __init__(self,client,key_arn):
        if not re.fullmatch(r"arn:aws:kms:ap-northeast-1:[0-9]{12}:key/[0-9a-f-]+",key_arn):
            raise StoreError("invalid_key")
        self.client,self.key_arn=client,key_arn

    def encrypt(self,secret,url,context):
        try:
            r=self.client.encrypt(KeyId=self.key_arn,Plaintext=_json({"secret":secret,"url":url}).encode("ascii"),EncryptionContext=context)
            if r.get("KeyId")!=self.key_arn:
                raise StoreError("key_mismatch")
            return base64.b64encode(r["CiphertextBlob"]).decode("ascii")
        except (BotoCoreError,ClientError,KeyError,ValueError):
            raise StoreError("encrypt_failed") from None

    def decrypt(self,ciphertext,context):
        try:
            r=self.client.decrypt(KeyId=self.key_arn,CiphertextBlob=base64.b64decode(ciphertext,validate=True),
                                  EncryptionContext=context)
            if r.get("KeyId")!=self.key_arn:
                raise StoreError("key_mismatch")
            payload=_decode_response(r["Plaintext"])
            if type(payload) is not dict or set(payload)!={"secret","url"} or type(payload["url"]) is not str:
                raise ValueError()
            _key(payload["secret"])
            return payload["url"],payload["secret"]
        except (BotoCoreError,ClientError,KeyError,ValueError,UnicodeError):
            raise StoreError("decrypt_failed") from None


class EventsService:
    def __init__(self,store,protector,transport,auth_expires,*,clock=None):
        self.store,self.protector,self.transport=store,protector,transport
        self.auth_expires=auth_expires
        self.clock=clock or (lambda:int(time.time()))

    @classmethod
    def from_environment(cls,auth_expires):
        if os.environ.get("PILOT_EVENTS_ENABLED")!="YES" or os.environ.get("PILOT_ROLE")!="analyst":
            raise _temporary()
        store,protector,transport=_environment_components()
        return cls(store,protector,transport,auth_expires)

    def _valid_now(self,now):
        if type(now) is not int or not self.store.start<=now<min(self.store.end,self.auth_expires):
            raise _err()

    def _parse(self,params,subscribe):
        required={"name","arguments","delivery"}
        optional={"cursor","ttlMs","maxAgeMs"} if subscribe else set()
        if type(params) is not dict or not required<=params.keys()<=required|optional:
            raise _err()
        if params["name"]!=EVENT_NAME or params["arguments"]!={"feed_id":self.store.feed}:
            raise _err()
        delivery=params["delivery"]
        if type(delivery) is not dict or set(delivery)!=( {"mode","url","secret"} if subscribe else {"mode","url"}) or delivery["mode"]!="webhook":
            raise _err()
        try:
            target=validate_target(delivery["url"],self.transport.allowed_host)
        except WebhookError:
            if subscribe:
                raise EventsError(-32015,"Callback verification failed","challenge_failed") from None
            raise _err() from None
        if subscribe:
            if params.get("cursor") is not None:
                raise _err()
            for k in ("ttlMs","maxAgeMs"):
                v=params.get(k)
                if v is not None and (type(v) is not int or not 0<=v<=2**53-1):
                    raise _err()
            if params.get("ttlMs") is not None and params["ttlMs"]<1000:
                raise _err()
            try:
                key=_key(delivery["secret"])
                if not 24<=len(key)<=64:
                    raise ValueError()
            except (ValueError,TypeError,AttributeError):
                raise _err() from None
        return target,delivery

    def call(self,method,params,now):
        self._valid_now(now)
        try:
            if method=="events/list":
                if type(params) is not dict or not params.keys()<= {"cursor"} or params.get("cursor") is not None:
                    raise _err()
                feed={"type":"string","enum":[self.store.feed]}
                return {"events":[{"name":EVENT_NAME,
                    "description":"An approved fictional edition has been stored. Retrieve it with the authorized pending tool.",
                    "delivery":["webhook"],"inputSchema":{"type":"object","properties":{"feed_id":feed},
                    "required":["feed_id"],"additionalProperties":False},
                    "payloadSchema":{"type":"object","properties":{"feed_id":feed,"edition_id":{"type":"string","format":"uuid"}},
                    "required":["feed_id","edition_id"],"additionalProperties":False}}]}
            if method=="events/unsubscribe":
                target,_=self._parse(params,False)
                sid=_sub_id(self.store.actor,target.url,params["arguments"])
                if not self.store.revoke(self.store.subscription(),sid,now):
                    raise _temporary()
                return {}
            if method=="events/subscribe":
                return self._subscribe(params,now)
            raise EventsError(-32601,"Event method not found")
        except StoreError:
            raise _temporary() from None

    def _subscribe(self,params,now):
        target,delivery=self._parse(params,True)
        secret=delivery["secret"];digest=_digest(secret)
        lease=min(self.store.end,self.auth_expires,now+MAX_SUB_SECONDS)
        if params.get("ttlMs") is not None:
            lease=min(lease,now+params["ttlMs"]//1000)
        if lease<=now:
            raise _err()
        sid=_sub_id(self.store.actor,target.url,params["arguments"])
        old=self.store.subscription()
        live=old and old.get("state")=="active" and old.get("lease_until",0)>now and old.get("authority_until",0)>now
        if live and (old.get("subscription_id")!=sid or old.get("actor")!=self.store.actor):
            raise _temporary() # one active synthetic subscription only
        same=bool(live and old["subscription_id"]==sid and old["actor"]==self.store.actor)
        same_key=bool(same and hmac.compare_digest(old["secret_digest"],digest))
        generation=old["generation"] if same else ((old or {}).get("generation",0)+1)
        key_version=old["key_version"] if same_key else ((old["key_version"]+1) if same else 1)
        cached=bool(same_key and old.get("verified_until",0)>now)
        if not cached:
            if not self.store.reserve_verification(now):
                raise _temporary()
            challenge=secrets.token_urlsafe(24)
            verify_id=str(uuid.uuid4())
            raw=_json({"type":"verification","challenge":challenge}).encode()
            headers=_headers(raw,verify_id,sid,secret,now)
            try:
                result=self.transport.post(target.url,raw,headers,read_limit=2048,not_after=lease)
                # Single fresh challenge; response is data only, no outbound actions.
                reply=_decode_response(result.body)
                echoed=reply.get("challenge") if type(reply) is dict else None
                if (not 200<=result.status<300 or type(echoed) is not str or
                        not hmac.compare_digest(challenge.encode("ascii"),echoed.encode("utf-8"))):
                    raise WebhookError("challenge_failed")
            except (WebhookError, ValueError, TypeError, UnicodeError, OSError) as exc:
                reason="timeout" if isinstance(exc,WebhookError) and exc.reason=="timeout" else "challenge_failed"
                raise EventsError(-32015,"Callback verification failed",reason) from None
        current=max(now,self.clock())
        if current>=lease:
            raise EventsError(-32015,"Callback verification failed","timeout")
        quota=None if same else self.store.quota()
        row={"actor":self.store.actor,"subscription_id":sid,
             "callback_digest":hashlib.sha256(target.url.encode("ascii")).hexdigest(),
             "generation":generation,"key_version":key_version,"secret_digest":digest,"state":"active",
             "lease_until":lease,"authority_until":self.auth_expires,"version":(old["version"]+1 if old else 1),
             "fence":old["fence"] if same else quota["accepted"] if quota else 0,
             "verified_until":old["verified_until"] if cached else min(current+VERIFY_CACHE_SECONDS,lease)}
        # Refresh same live identity preserves delivery generation and original
        # no-replay fence. Secret replacement rotates only key_version, preserves
        # the same event IDs and provides a short Standard Webhooks dual-sign span.
        if same_key:
            row["encrypted_secret"]=old["encrypted_secret"]
            if old.get("rotation_until",0)>current:
                for k in ("previous_encrypted_secret","previous_key_version","rotation_until"):
                    row[k]=old[k]
                row["rotation_until"]=min(row["rotation_until"],lease)
        else:
            row["encrypted_secret"]=self.protector.encrypt(secret,target.url,_context(self.store,row,key_version))
            if same:
                row["previous_encrypted_secret"]=old["encrypted_secret"]
                row["previous_key_version"]=old["key_version"]
                row["rotation_until"]=min(current+ROTATION_SECONDS,lease,old["lease_until"],old["authority_until"])
        if not self.store.save_subscription(row,old,fence_quota=quota,new_generation=not same):
            raise _temporary()
        return {"id":sid,"refreshBefore":_stamp(lease),"cursor":None,"truncated":False}


def _wire_body(store,event):
    """Serialize the precise OpenAI event envelope once from the immutable
    accepted outbox row (not from a caller or provider supplied payload)."""
    eid,sid=event["edition_id"],event["event_id"]
    if str(uuid.UUID(eid))!=eid or str(uuid.UUID(sid))!=sid:
        raise StoreError("bad_event")
    expected={"edition_id":eid,"event_id":sid,"feed_id":store.feed,"event_type":EVENT_NAME}
    if (event.get("body")!=_json(expected) or
        hashlib.sha256(event["body"].encode()).hexdigest()!=event.get("body_digest")):
        raise StoreError("bad_event")
    return _json({"eventId":sid,"name":EVENT_NAME,"timestamp":_stamp(event["stored_at"]),
        "data":{"feed_id":store.feed,"edition_id":eid},"cursor":None})


class EventWorker:
    def __init__(self,store,protector,transport,*,clock=None):
        self.store,self.protector,self.transport=store,protector,transport
        self.clock=clock or (lambda:int(time.time()))

    def _same(self,first,latest,now):
        return bool(self.store.active(latest,now) and latest["generation"]==first["generation"]
                    and latest["subscription_id"]==first["subscription_id"])

    def run_one(self):
        now=self.clock()
        sub=self.store.subscription()
        if not self.store.active(sub,now):
            return "inactive"
        # One request per scheduler tick. No external actor-supplied target.
        for event in self.store.events(sub["fence"]):
            body=_wire_body(self.store,event)
            claim=self.store.claim_delivery(sub,event["event_id"],body,now)
            if not claim:
                continue
            latest=self.store.subscription()
            current=self.clock()
            if not self._same(sub,latest,current):
                return self.store.finish(sub,claim,"stale_unknown","authority_changed",current)
            try:
                url,secret=self.protector.decrypt(latest["encrypted_secret"],
                                             _context(self.store,latest,latest["key_version"]))
                if (hashlib.sha256(url.encode("ascii")).hexdigest()!=latest["callback_digest"] or
                        not hmac.compare_digest(_digest(secret),latest["secret_digest"])):
                    raise StoreError("secret_or_url_mismatch")
                previous=None
                if latest.get("rotation_until",0)>current:
                    old_url,previous=self.protector.decrypt(latest["previous_encrypted_secret"],
                                                   _context(self.store,latest,latest["previous_key_version"]))
                    if old_url!=url:
                        raise StoreError("secret_or_url_mismatch")
                before=self.clock()
                check=self.store.subscription()
                if not self._same(latest,check,before) or before>=claim["lease_until"]:
                    return self.store.finish(latest,claim,"stale_unknown","authority_changed",before)
                if check["key_version"]!=latest["key_version"]:
                    state="retry_wait" if claim["attempts"]<self.store.MAX_ATTEMPTS else "terminal"
                    return self.store.finish(check,claim,state,"key_rotated",before)
                if check.get("rotation_until",0)<=before:
                    previous=None
                h=_headers(body.encode(),event["event_id"],check["subscription_id"],secret,before,previous)
                cutoff=min(self.store.end,check["lease_until"],check["authority_until"],claim["lease_until"])
                result=self.transport.post(url,body.encode(),h,not_after=cutoff)
                status=result.status
                if 200<=status<300:
                    state,reason="accepted","http_receipt_only"
                elif status in (410,413):
                    state,reason="terminal","http_"+str(status)
                elif status in (408,429) or 500<=status<600:
                    state,reason=("retry_wait" if claim["attempts"]<self.store.MAX_ATTEMPTS else "terminal"),"transient_http"
                else:
                    state,reason="terminal","http_rejected"
            except WebhookError as exc:
                fatal=exc.reason in ("unsafe_destination","unsafe_tls","tls_verification_failed","redirect",
                                      "invalid_payload","authority_expired")
                state,reason=("terminal" if fatal or claim["attempts"]>=self.store.MAX_ATTEMPTS else "retry_wait"),exc.reason
            except StoreError:
                state,reason="terminal","secret_or_state_unavailable"
            return self.store.finish(latest,claim,state,reason,self.clock())
        return "no_pending_event"


def _environment_components():
    if os.environ.get("PILOT_EVENTS_ENABLED")!="YES":
        raise StoreError("disabled")
    import boto3
    cfg=Config(connect_timeout=2,read_timeout=3,retries={"total_max_attempts":1})
    ddb=boto3.client("dynamodb",region_name="ap-northeast-1",config=cfg)
    kms=boto3.client("kms",region_name="ap-northeast-1",config=cfg)
    actor=_actor(os.environ["JWT_ISSUER"],os.environ["JWT_AUDIENCE"],os.environ["JWT_SUBJECT"],os.environ["JWT_SCOPE"])
    store=EventStore(ddb,os.environ["TABLE_NAME"],os.environ["EVENT_TABLE_NAME"],os.environ["PILOT_FEED"],actor,
                     int(os.environ["PILOT_START_EPOCH"]),int(os.environ["PILOT_END_EPOCH"]))
    return store,KmsProtector(kms,os.environ["EVENT_KEY_ARN"]),SafeWebhook(os.environ["EVENT_CALLBACK_HOST"])


def dispatch_handler(event,context):
    if os.environ.get("PILOT_EVENTS_ENABLED")!="YES":
        return {"status":"disabled"}
    try:
        # Fail closed outside the configured trial before contacting AWS SDK.
        now=int(time.time())
        if not int(os.environ["PILOT_START_EPOCH"])<=now<int(os.environ["PILOT_END_EPOCH"]):
            return {"status":"inactive"}
        store,protector,transport=_environment_components()
        return {"status":EventWorker(store,protector,transport).run_one()}
    except Exception:
        # No callback URLs, secrets, event bodies or stack traces in logs.
        return {"status":"unavailable"}
