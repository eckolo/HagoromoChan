"""Pure V2 morning/evening-to-existing-delivery handoff. No network/send.
Actual prior delivered selections must come from the caller's private ledger,
not receipt/ready evidence alone. Legacy 08:30 default retained for old records.
"""
import datetime as dt
import re
import json
import post_core as p

# A trusted daily ledger is separate from each bounded original. Keep a
# byte ceiling, not the old arbitrary 200-entry count, and never truncate.
MAX_PUBLISHED_BYTES = 1048576
RECEIPT_HEALTH=("not_attempted","confirmed","failed","unknown")
TIME=re.compile(r"(?:[01][0-9]|2[0-3]):[0-5][0-9]\Z",re.ASCII)

def bounds(day,cutoff_jst="08:30"):
    d=dt.date.fromisoformat(day)
    if d.isoformat()!=day:raise p.IntakeError("daily_date")
    p.req(type(cutoff_jst) is str and TIME.fullmatch(cutoff_jst),"daily_cutoff_format")
    hour,minute=map(int,cutoff_jst.split(":"))
    midnight=dt.datetime.combine(d,dt.time.min,p.JST).astimezone(p.UTC)
    cutoff=dt.datetime.combine(d,dt.time(hour,minute),p.JST).astimezone(p.UTC)
    return midnight,cutoff

def _ready(v,*,kind,day,completed_at,validator_ref,selected_item_ids,receipt_health,previous=None,cutoff_jst,earlier_published_items=None,shared_source_reviewed_item_ids=None):
    midnight,cutoff=bounds(day,cutoff_jst);completed=p.utc(completed_at)
    p.req(isinstance(validator_ref,str) and re.fullmatch(r"[0-9a-f]{40}",validator_ref),"validator_ref")
    p.req(receipt_health in RECEIPT_HEALTH,"receipt_health")
    h=v["header"];s=v["source"];current=v.get("current_source",s)
    p.req(not v["historical"] and h["kind"]==kind and h["recipient"]=="hagoromo" and h["sender"]=="fumibato",
          "not_daily_morning" if kind=="morning" else "not_daily_evening")
    start,end=(midnight-dt.timedelta(days=1),midnight) if kind=="morning" else (midnight,midnight+dt.timedelta(hours=17))
    p.req(p.utc(h["window"]["start"])==start and p.utc(h["window"]["end"])==end,"daily_issue_mismatch")
    p.req(end<=p.metadata_time(s["server_modified"])<=completed<=cutoff,"daily_cutoff")
    p.req(v["content_sha256"]==p.digest_post(h,v["body"]),"content_conflict")
    p.verify_previous(v,previous)
    p.req(type(selected_item_ids) is list and len(selected_item_ids)<=p.selection_limit(h),"selected_items")
    for item_id in selected_item_ids:p.valid_uuid(item_id)
    p.req(len(set(selected_item_ids))==len(selected_item_ids),"selected_items")
    items=h["news"]["items"]
    p.req(set(selected_item_ids)<={i["item_id"] for i in items},"selected_items")
    expanded = p.capacity_policy(h)
    reviewed_shared = set()
    if kind=="evening":
        # Existing receipt-backed ledger remains necessary. Exact identity
        # reuse is always a duplicate. A shared article source may support a
        # different topic, but only the trusted caller can establish this.
        ids,sources=published_keys(earlier_published_items, expanded=expanded)
        if expanded:
            evidence=[] if shared_source_reviewed_item_ids is None else shared_source_reviewed_item_ids
            p.req(type(evidence) is list and len(evidence)<=len(selected_item_ids),"shared_source_review")
            for item_id in evidence:p.valid_uuid(item_id)
            reviewed_shared=set(evidence)
            p.req(len(reviewed_shared)==len(evidence) and reviewed_shared<=set(selected_item_ids),"shared_source_review")
        else:
            p.req(shared_source_reviewed_item_ids is None,"shared_source_review")
        actual_overlap=set()
        for item in items:
            if item["item_id"] not in selected_item_ids:continue
            p.req(item["item_id"] not in ids,"evening_duplicate")
            if {p.source_id(s["url"]) for s in item["original_sources"]}&sources:
                actual_overlap.add(item["item_id"])
        p.req(actual_overlap<=reviewed_shared,"evening_duplicate")
        p.req(reviewed_shared==actual_overlap,"shared_source_review")
    result={"schema_version":1,"state":"verified_daily_ready" if kind=="morning" else "verified_evening_ready",
            "edition_date":day,"validator_ref":validator_ref,"completed_at":completed_at,
            "post_id":h["post_id"],"revision":h["revision"],
            "source":dict(s),"content_sha256":v["content_sha256"],
            "coverage":h["news"]["coverage"],"selected_items":[i for i in items if i["item_id"] in selected_item_ids],
            "receipt_health":receipt_health,
            "original_reference":{"kind":"existing_file_identity","path":current["path"],"file_id":current["file_id"],"rev":current["rev"]}}
    if kind=="evening" and expanded:
        result["shared_source_reviewed_item_ids"] = [i["item_id"] for i in items if i["item_id"] in reviewed_shared]
    return result

def published_keys(entries, *, expanded=False):
    p.req(type(entries) is list and (expanded or len(entries)<=200),"published_items")
    if expanded:
        # A bound distinct from original issue limits; failure stops ready
        # creation rather than dropping evidence from the earlier ledger.
        raw=json.dumps(entries,ensure_ascii=False,separators=(",",":"),allow_nan=False).encode("utf-8")
        p.req(len(raw)<=MAX_PUBLISHED_BYTES,"published_items_size")
    ids=set();sources=set()
    for item in entries:
        p.keys(item,("item_id","source_urls"))
        p.valid_uuid(item["item_id"]);ids.add(item["item_id"])
        p.req(type(item["source_urls"]) is list and 1<=len(item["source_urls"])<=p.MAX_SOURCES,"published_items")
        for url in item["source_urls"]:
            p.req(type(url) is str,"published_items")
            from urllib.parse import urlsplit
            host=urlsplit(url).hostname
            p.public_https_url(url,x=host in ("x.com","www.x.com","twitter.com","www.twitter.com"))
            sources.add(p.source_id(url))
    return ids,sources

def ready_record(v,*,day,completed_at,validator_ref,selected_item_ids,receipt_health,previous=None,cutoff_jst="08:30"):
    return _ready(v,kind="morning",day=day,completed_at=completed_at,validator_ref=validator_ref,
                  selected_item_ids=selected_item_ids,receipt_health=receipt_health,previous=previous,cutoff_jst=cutoff_jst)

def evening_ready_record(v,*,day,completed_at,validator_ref,selected_item_ids,receipt_health,earlier_published_items,previous=None,shared_source_reviewed_item_ids=None):
    return _ready(v,kind="evening",day=day,completed_at=completed_at,validator_ref=validator_ref,
                  selected_item_ids=selected_item_ids,receipt_health=receipt_health,earlier_published_items=earlier_published_items,
                  previous=previous,cutoff_jst="18:00",shared_source_reviewed_item_ids=shared_source_reviewed_item_ids)

def _status(record,*,kind,day,now,source_observation,cutoff_jst):
    _,cutoff=bounds(day,cutoff_jst)
    p.req(isinstance(now,dt.datetime) and now.tzinfo is not None,"timestamp")
    p.req(source_observation in ("missing","unverified","conflict","unknown","late","ready"),"source_observation")
    wait_key="daily_should_wait" if kind=="morning" else "evening_should_wait"
    def result(status,include=False,**kw):
        return {"status":status,wait_key:False,"include_news":include,**kw}
    if record is None:
        p.req(source_observation!="ready","ready_missing")
        return result(source_observation)
    expected="verified_daily_ready" if kind=="morning" else "verified_evening_ready"
    p.req(source_observation=="ready" and record["state"]==expected,"ready_conflict")
    if record["edition_date"]!=day:return result("wrong_issue")
    if p.utc(record["completed_at"])>cutoff or p.utc(record["completed_at"])>now.astimezone(p.UTC):
        return result("late")
    return result("ready",True,receipt_health=record["receipt_health"])

def daily_status(record,*,day,now,source_observation,cutoff_jst="08:30"):
    return _status(record,kind="morning",day=day,now=now,source_observation=source_observation,cutoff_jst=cutoff_jst)

def evening_status(record,*,day,now,source_observation):
    return _status(record,kind="evening",day=day,now=now,source_observation=source_observation,cutoff_jst="18:00")
