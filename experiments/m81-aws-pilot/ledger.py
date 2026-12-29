"""Restricted synthetic-feed DDB ledger; no outbound callback/dispatch."""
from __future__ import annotations
import datetime as dt
import hashlib
import json
import os
import re
import uuid
from decimal import Decimal
from boto3.dynamodb.types import TypeDeserializer, TypeSerializer
from botocore.config import Config
from botocore.exceptions import BotoCoreError, ClientError

class LedgerError(Exception):
    def __init__(self, code, message):
        super().__init__(message)
        self.code, self.message = code, message

_S, _D = TypeSerializer(), TypeDeserializer()

def _encode(obj):
    return {k: _S.serialize(v) for k,v in obj.items()}

def _plain(v):
    if isinstance(v, Decimal):
        if not v.is_finite() or v != v.to_integral_value():
            raise LedgerError("integrity","Unexpected numeric value")
        return int(v)
    if isinstance(v, dict): return {k:_plain(x) for k,x in v.items()}
    if isinstance(v, list): return [_plain(x) for x in v]
    return v

def _decode(item):
    return _plain({k:_D.deserialize(v) for k,v in item.items()})

def _uuid(value):
    try: parsed=uuid.UUID(value)
    except (TypeError, ValueError, AttributeError):
        raise LedgerError("invalid","Invalid operation ID") from None
    if str(parsed)!=value or not parsed.int:
        raise LedgerError("invalid","Invalid operation ID")
    return value

def _hash(value):
    if not isinstance(value,str) or not re.fullmatch(r"[0-9a-f]{64}",value):
        raise LedgerError("invalid","Invalid canonical digest")

def _claim_hash(claim_id):
    return hashlib.sha256(claim_id.encode("ascii")).hexdigest()

def _epoch(value):
    try:
        date=dt.datetime.fromisoformat(value.replace("Z","+00:00"))
        if date.tzinfo is None: raise ValueError()
        return int(date.timestamp())
    except (ValueError,TypeError,AttributeError,OverflowError):
        raise LedgerError("invalid","Invalid issue timestamp") from None

class Ledger:
    LEASE_SECONDS=120
    MAX_CLAIMS=5
    def __init__(self,client,table,feed,start,end,max_editions=100):
        if (not re.fullmatch(r"m81-synthetic(?:-[a-z0-9-]+)?",feed) or len(feed)>64
            or not re.fullmatch(r"[a-zA-Z0-9_.-]{3,255}",table)
            or type(start) is not int or type(end) is not int or not 0<end-start<=7*86400
            or not 1<=max_editions<=100):
            raise LedgerError("configuration","Invalid dedicated pilot config")
        self.client,self.table,self.feed=client,table,feed
        self.pk,self.start,self.end="FEED#"+feed,start,end
        self.limit=max_editions

    @classmethod
    def from_environment(cls):
        # Production only. Tests explicitly inject loopback client/dummy keys.
        import boto3
        client=boto3.client("dynamodb",region_name="ap-northeast-1",
            config=Config(connect_timeout=2,read_timeout=3,retries={"total_max_attempts":1}))
        return cls(client,os.environ["TABLE_NAME"],os.environ["PILOT_FEED"],
                   int(os.environ["PILOT_START_EPOCH"]),int(os.environ["PILOT_END_EPOCH"]),
                   int(os.environ.get("PILOT_MAX_EDITIONS","100")))

    def _active(self,now):
        if type(now)is not int or not self.start<=now<self.end:
            raise LedgerError("closed","Pilot is not active")

    def _key(self,sk): return _encode({"pk":self.pk,"sk":sk})

    def _get(self,sk):
        try:
            row=self.client.get_item(TableName=self.table,Key=self._key(sk),ConsistentRead=True).get("Item")
            return _decode(row) if row else None
        except (BotoCoreError,ClientError):
            raise LedgerError("retryable","Receipt unavailable; retry the same operation") from None

    def _put(self,sk,body):
        return {"Put":{"TableName":self.table,"Item":_encode({"pk":self.pk,"sk":sk,**body}),
                       "ConditionExpression":"attribute_not_exists(sk)"}}

    def _txn(self,items):
        try:
            self.client.transact_write_items(TransactItems=items)
            return True
        except (BotoCoreError,ClientError):
            # Uncertain outcome must be resolved via a strong read. Never assume success.
            return False

    def _edition_receipt(self,item,digest,status):
        if item["digest"]!=digest:
            raise LedgerError("conflict","Edition ID already exists with another digest")
        return {"status":status,"edition_id":item["edition_id"],"digest":item["digest"],
                "stored_at":item["stored_at"],"event_id":item["event_id"]}

    def publish(self,edition,digest,now):
        self._active(now);_hash(digest)
        eid=_uuid(edition.get("edition_id"));key="ISSUE#"+eid
        existing=self._get(key)
        if existing:return self._edition_receipt(existing,digest,"duplicate")
        issued=_epoch(edition["issued_at"])
        if not self.start<=issued<self.end or issued>now:
            raise LedgerError("invalid","Issue timestamp outside active window")
        correction=edition.get("correction_of");checks=[]
        if edition.get("edition_kind")=="correction":
            correction=_uuid(correction)
            if correction==eid:raise LedgerError("invalid","An edition cannot correct itself")
            source=self._get("ISSUE#"+correction)
            if not source or source["issued_epoch"]>=issued:
                raise LedgerError("invalid","Correction must refer to an earlier issue in the same feed")
            checks.append({"ConditionCheck":{"TableName":self.table,"Key":self._key("ISSUE#"+correction),
                "ConditionExpression":"attribute_exists(sk) AND issued_epoch < :issued",
                "ExpressionAttributeValues":_encode({":issued":issued})}})
        elif correction is not None:
            raise LedgerError("invalid","Only a correction may name its earlier issue")
        # Allocate a monotonic accepted-edition sequence in the same transaction.
        # This fences subscribe/no-replay against concurrent publication.
        quota=self._get("QUOTA")
        prior=quota["accepted"] if quota else 0
        if prior>=self.limit:raise LedgerError("quota","Accepted-edition quota reached")
        sequence=prior+1
        event_id=str(uuid.uuid5(uuid.NAMESPACE_URL,"m81-pilot/"+self.feed+"/"+eid))
        # Internal outbox body; not a registered OpenAI event envelope.
        body=json.dumps({"edition_id":eid,"event_id":event_id,"feed_id":self.feed,
                   "event_type":"news.issue.created"},ensure_ascii=True,sort_keys=True,separators=(",",":"))
        item={"edition_id":eid,"edition":edition,"issued_epoch":issued,"stored_at":now,
              "digest":digest,"event_id":event_id,"edition_seq":sequence}
        actions=[
            self._put(key,item),
            self._put("WORK#"+eid,{"edition_id":eid,"phase":"pending","version":0,"attempts":0,"stored_at":now}),
            self._put("EVENT#"+event_id,{"edition_id":eid,"event_id":event_id,"phase":"pending_not_dispatched",
                "body":body,"body_digest":hashlib.sha256(body.encode()).hexdigest(),"stored_at":now,
                "edition_seq":sequence}),
            {"Update":{"TableName":self.table,"Key":self._key("QUOTA"),
                "UpdateExpression":"SET #n = :next",
                "ConditionExpression":("attribute_not_exists(#n)" if quota is None else "#n = :prior"),
                "ExpressionAttributeNames":{"#n":"accepted"},
                "ExpressionAttributeValues":_encode({":next":sequence, **({":prior":prior} if quota is not None else {})})}},*checks]
        if self._txn(actions):return self._edition_receipt(item,digest,"accepted")
        existing=self._get(key)
        if existing:return self._edition_receipt(existing,digest,"duplicate")
        quota=self._get("QUOTA")
        if quota and quota["accepted"]>=self.limit:raise LedgerError("quota","Accepted-edition quota reached")
        raise LedgerError("retryable","No confirmed receipt; retry the same edition ID and digest")

    def pending(self,now):
        self._active(now)
        try:
            rows=self.client.query(TableName=self.table,KeyConditionExpression="pk = :feed AND begins_with(sk, :work)",
                ExpressionAttributeValues=_encode({":feed":self.pk,":work":"WORK#"}),ConsistentRead=True,Limit=101)
        except (ClientError,BotoCoreError):raise LedgerError("retryable","Pending receipt unavailable") from None
        if rows.get("LastEvaluatedKey") or len(rows.get("Items",[]))>self.limit:
            raise LedgerError("integrity","Dedicated pilot bounds exceeded")
        available,exhausted=[],[]
        for raw in rows.get("Items",[]):
            item=_decode(raw)
            if item["phase"]=="pending" or (item["phase"]=="claimed" and item["lease_until"]<=now):
                if item["attempts"]>=self.MAX_CLAIMS:exhausted.append(item["edition_id"])
                else:available.append({"edition_id":item["edition_id"],"stored_at":item["stored_at"]})
        available.sort(key=lambda r:(r["stored_at"],r["edition_id"]))
        return {"pending":available,"manual_review":sorted(exhausted)}

    def _claim_receipt(self,eid,cid,work,now):
        issue=self._get("ISSUE#"+eid)
        if not issue:raise LedgerError("integrity","Missing original issue")
        if work["lease_until"]<=now:raise LedgerError("stale","Claim already expired; use new ID")
        return {"status":"claimed","edition":issue["edition"],"edition_id":eid,"digest":issue["digest"],
                "claim_id":cid,"version":work["version"],"lease_until":work["lease_until"]}

    def claim(self,edition_id,claim_id,now):
        self._active(now)
        eid,cid=_uuid(edition_id),_uuid(claim_id);hashed=_claim_hash(cid)
        key,tombstone="WORK#"+eid,"CLAIM#"+eid+"#"+hashed
        work=self._get(key)
        if not work:raise LedgerError("not_found","No such issue in this feed")
        if work["phase"]=="processed":raise LedgerError("conflict","Issue already analysed")
        if work.get("claim_hash")==hashed:return self._claim_receipt(eid,cid,work,now)
        if work["phase"]=="claimed" and work["lease_until"]>now:raise LedgerError("busy","Another claim active")
        if self._get(tombstone):raise LedgerError("stale","Claim ID was already used")
        if work["attempts"]>=self.MAX_CLAIMS:raise LedgerError("quota","Claim attempts exhausted")
        version,until=work["version"]+1,min(self.end,now+self.LEASE_SECONDS)
        values={":claimed":"claimed",":pending":"pending",":now":now,":hash":hashed,":version":work["version"],
                ":next":version,":until":until,":attempts":work["attempts"]+1,":max":self.MAX_CLAIMS}
        actions=[{"Update":{"TableName":self.table,"Key":self._key(key),
            "UpdateExpression":"SET #p=:claimed, claim_hash=:hash, #v=:next, lease_until=:until, attempts=:attempts",
            "ConditionExpression":"#v=:version AND attempts < :max AND (#p=:pending OR (#p=:claimed AND lease_until <= :now))",
            "ExpressionAttributeNames":{"#p":"phase","#v":"version"},"ExpressionAttributeValues":_encode(values)}},
            self._put(tombstone,{"edition_id":eid,"claim_hash":hashed,"version":version,"lease_until":until})]
        if self._txn(actions):return self._claim_receipt(eid,cid,{"version":version,"lease_until":until},now)
        latest=self._get(key)
        if latest and latest["phase"]=="claimed" and latest.get("claim_hash")==hashed:
            return self._claim_receipt(eid,cid,latest,now)
        if latest and latest["phase"]=="claimed" and latest["lease_until"]>now:raise LedgerError("busy","Another claim active")
        raise LedgerError("retryable","No confirmed claim; retry the same claim ID")

    def _commit_receipt(self,eid,hashed,digest,status):
        row=self._get("RESULT#"+eid)
        if not row or row["claim_hash"]!=hashed or row["digest"]!=digest:
            raise LedgerError("conflict","An incompatible analysis was committed")
        return {"status":status,"edition_id":eid,"digest":digest,"committed_at":row["committed_at"],"outcome":row["result"]["outcome"]}

    def commit(self,edition_id,claim_id,result,digest,now):
        self._active(now);_hash(digest)
        eid,cid=_uuid(edition_id),_uuid(claim_id);hashed=_claim_hash(cid);key="WORK#"+eid
        work=self._get(key)
        if not work:raise LedgerError("not_found","No such issue in this feed")
        if work["phase"]=="processed":return self._commit_receipt(eid,hashed,digest,"duplicate")
        if work["phase"]!="claimed" or work.get("claim_hash")!=hashed or work["lease_until"]<=now:
            raise LedgerError("stale","Current claim and its absolute lease required")
        values={":claimed":"claimed",":done":"processed",":hash":hashed,":now":now,":version":work["version"],
                ":next":work["version"]+1,":digest":digest}
        actions=[{"Update":{"TableName":self.table,"Key":self._key(key),
            "UpdateExpression":"SET #p=:done, #v=:next, result_digest=:digest, committed_at=:now",
            "ConditionExpression":"#p=:claimed AND claim_hash=:hash AND #v=:version AND lease_until > :now",
            "ExpressionAttributeNames":{"#p":"phase","#v":"version"},"ExpressionAttributeValues":_encode(values)}},
            self._put("RESULT#"+eid,{"edition_id":eid,"claim_hash":hashed,"digest":digest,"result":result,"committed_at":now})]
        if self._txn(actions):
            return {"status":"accepted","edition_id":eid,"digest":digest,"committed_at":now,"outcome":result["outcome"]}
        latest=self._get(key)
        if latest and latest["phase"]=="processed":return self._commit_receipt(eid,hashed,digest,"duplicate")
        raise LedgerError("retryable","No confirmed result; retry same claim ID and digest")
