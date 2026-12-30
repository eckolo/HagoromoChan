"""Pure V2 morning-to-existing-daily handoff. No network or send side effects.
Caller supplies a validated post, actual completion time and independently
verified selection. Existing daily delivery ledger is the sole send/retry
authority. A ready record never authorizes a send.
"""
import datetime as dt
import re
import post_core as p

RECEIPT_HEALTH=("not_attempted","confirmed","failed","unknown")
def bounds(day):
    d=dt.date.fromisoformat(day)
    if d.isoformat()!=day:raise p.IntakeError("daily_date")
    midnight=dt.datetime.combine(d,dt.time.min,p.JST).astimezone(p.UTC)
    cutoff=dt.datetime.combine(d,dt.time(8,30),p.JST).astimezone(p.UTC)
    return midnight,cutoff

def ready_record(v,*,day,completed_at,validator_ref,selected_item_ids,receipt_health,previous=None):
    """Build private evidence-only record. Receipts are not a daily send gate.
    A scheduled 08:30 run uses an already completed record, never waits for it.
    Caller rejects multiple morning IDs for same issue and selects only
    independently confirmed nonduplicate article IDs.
    """
    midnight,cutoff=bounds(day);completed=p.utc(completed_at)
    p.req(isinstance(validator_ref,str) and re.fullmatch(r"[0-9a-f]{40}",validator_ref),"validator_ref")
    p.req(receipt_health in RECEIPT_HEALTH,"receipt_health")
    h=v["header"];s=v["source"]
    p.req(not v["historical"] and h["kind"]=="morning" and h["recipient"]=="hagoromo" and h["sender"]=="fumibato","not_daily_morning")
    p.req(p.utc(h["window"]["start"])==midnight-dt.timedelta(days=1) and p.utc(h["window"]["end"])==midnight,"daily_issue_mismatch")
    p.req(p.metadata_time(s["server_modified"])<=completed<=cutoff,"daily_cutoff")
    p.req(v["content_sha256"]==p.digest_post(h,v["body"]),"content_conflict")
    p.verify_previous(v,previous)
    p.req(type(selected_item_ids) is list and len(selected_item_ids)<=p.MAX_ITEMS,"selected_items")
    for item_id in selected_item_ids:p.valid_uuid(item_id)
    p.req(len(set(selected_item_ids))==len(selected_item_ids),"selected_items")
    items=h["news"]["items"]
    p.req(set(selected_item_ids)<={i["item_id"] for i in items},"selected_items")
    return {"schema_version":1,"state":"verified_daily_ready","edition_date":day,
            "validator_ref":validator_ref,"completed_at":completed_at,
            "post_id":h["post_id"],"revision":h["revision"],
            "source":dict(s),"content_sha256":v["content_sha256"],
            "coverage":h["news"]["coverage"],"selected_items":[i for i in items if i["item_id"] in selected_item_ids],
            "receipt_health":receipt_health,
            "original_reference":{"kind":"existing_file_identity","path":s["path"],"file_id":s["file_id"],"rev":s["rev"]}}

def daily_status(record,*,day,now,source_observation):
    """Conservative intake status. Does not dispatch/schedule/retry.
    Observed no-ready reason is not fabricated data.
    A receipt write failure is separately surfaced but never blocks daily.
    """
    _,cutoff=bounds(day)
    p.req(isinstance(now,dt.datetime) and now.tzinfo is not None,"timestamp")
    p.req(source_observation in ("missing","unverified","conflict","unknown","late","ready"),"source_observation")
    if record is None:
        p.req(source_observation!="ready","ready_missing")
        return {"status":source_observation,"daily_should_wait":False,"include_news":False}
    p.req(source_observation=="ready" and record["state"]=="verified_daily_ready","ready_conflict")
    if record["edition_date"]!=day:return {"status":"wrong_issue","daily_should_wait":False,"include_news":False}
    if p.utc(record["completed_at"])>cutoff or p.utc(record["completed_at"])>now.astimezone(p.UTC):
        return {"status":"late","daily_should_wait":False,"include_news":False}
    return {"status":"ready","daily_should_wait":False,"include_news":True,"receipt_health":record["receipt_health"]}
