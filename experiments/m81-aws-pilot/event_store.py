"""Dedicated synthetic subscription/delivery table and cross-table CAS.

The news table is read-only to the worker; its monotonic acceptance counter
provides the no-replay subscription fence. No plaintext callback secret here.
"""
from __future__ import annotations
import hashlib
import json
import uuid
from botocore.exceptions import BotoCoreError, ClientError
from ledger import _encode, _decode


class StoreError(Exception):
    pass


class EventStore:
    MAX_EVENTS = 100
    MAX_ATTEMPTS = 3
    DELIVERY_LEASE_SECONDS = 30
    MAX_VERIFICATIONS = 512

    def __init__(self, client, news_table, event_table, feed, actor, start, end):
        if news_table == event_table or not 0 < end-start <= 7*86400:
            raise StoreError("invalid_configuration")
        self.client, self.news, self.table = client, news_table, event_table
        self.feed, self.pk, self.actor = feed, "FEED#"+feed, actor
        self.start, self.end = start, end

    def _key(self, sk):
        return _encode({"pk":self.pk,"sk":sk})

    def get(self, sk, *, news=False):
        try:
            item=self.client.get_item(TableName=self.news if news else self.table,
                Key=self._key(sk),ConsistentRead=True).get("Item")
            return _decode(item) if item else None
        except (BotoCoreError,ClientError):
            raise StoreError("read_failed") from None

    def _txn(self, actions):
        try:
            self.client.transact_write_items(TransactItems=actions)
            return True
        except (BotoCoreError,ClientError):
            # Uncertain result is resolved only by exact state readback.
            return False

    def _put(self, sk, row, previous):
        item={**row,"pk":self.pk,"sk":sk}
        p={"TableName":self.table,"Item":_encode(item),
           "ConditionExpression":"attribute_not_exists(sk)" if previous is None else "#v=:prior"}
        if previous is not None:
            p["ExpressionAttributeNames"]={"#v":"version"}
            p["ExpressionAttributeValues"]=_encode({":prior":previous["version"]})
        return {"Put":p}

    def quota(self):
        q=self.get("QUOTA",news=True)
        if q is not None and (type(q.get("accepted")) is not int or not 0<=q["accepted"]<=self.MAX_EVENTS):
            raise StoreError("bad_sequence")
        return q

    def subscription(self):
        return self.get("SUBSCRIPTION")

    def active(self, row, now):
        return bool(row and row.get("state")=="active" and row.get("actor")==self.actor
                    and self.start<=now<self.end and row.get("lease_until",0)>now
                    and row.get("authority_until",0)>now)

    def save_subscription(self, row, previous, *, fence_quota=None, new_generation=False):
        actions=[self._put("SUBSCRIPTION",row,previous)]
        if new_generation:
            condition={"TableName":self.news,"Key":self._key("QUOTA"),
                "ConditionExpression":"attribute_not_exists(sk)" if fence_quota is None else "accepted=:prior"}
            if fence_quota is not None:
                condition["ExpressionAttributeValues"]=_encode({":prior":fence_quota["accepted"]})
            actions.append({"ConditionCheck":condition})
        if self._txn(actions):
            return True
        # Exact readback tolerates a lost success response, not a concurrent differing write.
        return self.subscription()=={**row,"pk":self.pk,"sk":"SUBSCRIPTION"}

    def reserve_verification(self, now):
        # Bound authorized callback verification attempts independently from
        # publication quota. The 10s fence prevents a burst of challenges.
        previous=self.get("VERIFY_QUOTA")
        count=previous["attempts"] if previous else 0
        if count>=self.MAX_VERIFICATIONS or previous and previous["next_at"]>now:
            return False
        row={"attempts":count+1,"next_at":now+10,"version":previous["version"]+1 if previous else 1}
        if self._txn([self._put("VERIFY_QUOTA",row,previous)]):
            return True
        # A lost response does not authorize a second callback; only a
        # fresh reserved attempt after the fence may perform verification.
        return False

    def revoke(self, previous, subscription_id, now):
        if not previous or previous.get("actor")!=self.actor or previous.get("subscription_id")!=subscription_id:
            return True
        if previous.get("state")=="revoked":
            return True
        # Preserve identity/version fence; remove encrypted secret and sensitive callback URL.
        row={k:v for k,v in previous.items() if k not in (
            "encrypted_secret","secret_digest","verified_until","callback_url","callback_digest",
            "previous_encrypted_secret","previous_key_version","rotation_until")}
        row.update(state="revoked",version=previous["version"]+1,revoked_at=now)
        return self.save_subscription(row,previous)

    def _guard(self, sub, now):
        return {"ConditionCheck":{"TableName":self.table,"Key":self._key("SUBSCRIPTION"),
            "ConditionExpression":"#s=:active AND actor=:actor AND subscription_id=:id AND generation=:generation AND lease_until>:now AND authority_until>:now",
            "ExpressionAttributeNames":{"#s":"state"},
            "ExpressionAttributeValues":_encode({":active":"active",":actor":self.actor,
                ":id":sub["subscription_id"],":generation":sub["generation"],":now":now})}}

    def events(self, fence):
        try:
            data=self.client.query(TableName=self.news,KeyConditionExpression="pk=:pk AND begins_with(sk,:prefix)",
                ExpressionAttributeValues=_encode({":pk":self.pk,":prefix":"EVENT#"}),
                ConsistentRead=True,Limit=self.MAX_EVENTS+1)
        except (ClientError,BotoCoreError):
            raise StoreError("read_failed") from None
        if data.get("LastEvaluatedKey") or len(data.get("Items",[]))>self.MAX_EVENTS:
            raise StoreError("bad_sequence")
        rows=[]
        for item in data.get("Items",[]):
            row=_decode(item)
            seq=row.get("edition_seq")
            # Legacy outbox rows have no exact sequence; never replay them.
            if type(seq) is not int or not fence<seq<=self.MAX_EVENTS:
                continue
            rows.append(row)
        if len({r["edition_seq"] for r in rows})!=len(rows):
            raise StoreError("bad_sequence")
        return sorted(rows,key=lambda r:r["edition_seq"])

    @staticmethod
    def delivery_sk(sub,event_id):
        return "DELIVERY#"+sub["subscription_id"]+"#"+str(sub["generation"])+"#"+event_id

    def claim_delivery(self,sub,event_id,body,now):
        if not self.active(sub,now):
            return None
        sk=self.delivery_sk(sub,event_id)
        previous=self.get(sk)
        body_hash=hashlib.sha256(body.encode("utf-8")).hexdigest()
        if previous and (previous.get("body")!=body or previous.get("body_digest")!=body_hash
                or previous.get("actor")!=self.actor or previous.get("generation")!=sub["generation"]
                or previous.get("event_id")!=event_id or previous.get("subscription_id")!=sub["subscription_id"]):
            raise StoreError("immutable_body_conflict")
        if previous:
            if previous["state"] in ("accepted","terminal","stale_unknown"):
                return None
            if previous["attempts"]>=self.MAX_ATTEMPTS:
                if previous["state"]=="sending" and previous["lease_until"]<=now:
                    exhausted={**previous,"state":"stale_unknown","reason":"attempt_limit",
                        "version":previous["version"]+1,"finished_at":now}
                    self._finish_put(previous,exhausted)
                return None
            if previous["state"]=="sending" and previous["lease_until"]>now:
                return None
            if previous["state"]=="retry_wait" and previous["next_at"]>now:
                return None
        token=str(uuid.uuid4())
        row={"actor":self.actor,"subscription_id":sub["subscription_id"],"generation":sub["generation"],
             "event_id":event_id,"body":body,"body_digest":body_hash,"state":"sending",
             "attempts":(previous["attempts"]+1 if previous else 1),
             "version":(previous["version"]+1 if previous else 1),
             "lease_token":token,"lease_until":min(now+self.DELIVERY_LEASE_SECONDS,sub["lease_until"],sub["authority_until"]),
             "next_at":now}
        if self._txn([self._guard(sub,now),self._put(sk,row,previous)]):
            return {**row,"pk":self.pk,"sk":sk}
        actual=self.get(sk)
        if actual=={**row,"pk":self.pk,"sk":sk}:
            return actual
        return None

    def _finish_put(self,delivery,row,sub=None,now=None):
        sk=delivery["sk"]
        action=self._put(sk,row,delivery)
        # Version+token fence prevents old worker outcomes overwriting a re-claim.
        action["Put"]["ConditionExpression"]="#v=:prior AND lease_token=:token AND #s=:sending"
        action["Put"]["ExpressionAttributeNames"].update({"#s":"state"})
        action["Put"]["ExpressionAttributeValues"].update(_encode({":token":delivery["lease_token"],":sending":"sending"}))
        actions=([self._guard(sub,now)] if sub else [])+[action]
        if self._txn(actions):
            return True
        return self.get(sk)=={**row,"pk":self.pk,"sk":sk}

    def finish(self,sub,delivery,state,reason,now):
        row={**delivery,"state":state,"reason":reason,"version":delivery["version"]+1,"finished_at":now}
        if state=="retry_wait":
            row["next_at"]=now+60*delivery["attempts"]
        if self.active(sub,now) and self._finish_put(delivery,row,sub,now):
            return state
        # Revocation may race an already in-flight request. Do not certify
        # current delivery or re-send a stale generation; retain uncertainty.
        current=self.subscription()
        reason=("completion_unconfirmed" if self.active(current,now) and
                current["generation"]==sub["generation"] and current["subscription_id"]==sub["subscription_id"]
                else "authority_changed")
        stale={**delivery,"state":"stale_unknown","reason":reason,
               "version":delivery["version"]+1,"finished_at":now}
        self._finish_put(delivery,stale)
        return "stale_unknown"
