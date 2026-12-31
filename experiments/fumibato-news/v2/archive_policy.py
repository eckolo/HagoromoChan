"""Pure per-role mailbox archive plans. No I/O, permissions or move authority.

Receive/reject receipts are separate from V2 decision/claim/ack. A caller
durably commits a verified record and private attempt state before any
recipient-only move. After an ambiguous attempt, observe both exact paths;
never make a second move/copy/delete or create a replacement.
"""
import datetime as dt
import hashlib
import re
import post_core as p
import connector_v2 as c

# These structural errors can unambiguously invalidate the *observed bytes*.
# Temporal, missing parent/prior-evaluation, provider, extraction and generic
# metadata errors remain pending; a model's intuition is not evidence.
INVALID=frozenset(("invalid_markdown","invalid_json","duplicate_key","invalid_number",
    "complexity","invalid_text","invalid_fields","size","wrong_recipient",
    "path_mismatch","letter_news","reply_conflict","correction",
    "coverage_conflict","invalid_url","invalid_x_url","invalid_official_url",
    "invalid_checked_at","event_time","trending","source_missing","duplicate_source",
    "duplicate_item","source_time","source_outside_window","evidence_conflict","item_limit"))
# A record never contains the invalid body, external instruction or error data.
FIELDS={"schema_version","state","recipient","kind","post_id","revision",
        "source","digest_kind","digest","reason","recorded_at"}
ATTEMPTS=("known_none","prepared","attempted","unknown","confirmed","unavailable")
OBS=("absent_verified","snapshot","unknown","conflict")
NAME=re.compile(r"(morning|evening|extra|letter)-("+c.UUID+r")-r(0[1-9]|[1-9][0-9])\.md\Z")

def parts(path,role,box="inbox"):
    name=c.check_path(path,role,box)
    m=NAME.fullmatch(name)
    c.require(m is not None,"scope")
    kind,post_id,rev=m.group(1),m.group(2),int(m.group(3))
    p.valid_uuid(post_id)
    return kind,post_id,rev

def path_for(role,kind,post_id,rev,box):
    c.require(box in ("inbox","received","rejected"),"scope")
    name=p.inbox_path(role,kind,post_id,rev).rsplit("/",1)[-1]
    return c.folder(role,box)+"/"+name

def record_path(role,kind,post_id,rev,state):
    c.require(state in ("received","rejected"),"archive_state")
    name=path_for(role,kind,post_id,rev,"inbox").rsplit("/",1)[-1][:-3]
    return c.folder(role,"receipts")+"/"+name+"-"+state+".json"

def check_record_shape(record,role,*,expected_path=None):
    p.keys(record,FIELDS)
    p.req(type(record["schema_version"]) is int and record["schema_version"]==2
          and record["recipient"]==role and role in p.ROLES,"archive_record")
    state=record["state"]
    p.req(state in ("received","rejected"),"archive_state")
    orig=record["source"];p.keys(orig,("path","file_id","rev","server_modified"))
    kind,pid,rev=parts(orig["path"],role)
    p.req((record["kind"],record["post_id"],record["revision"])==(kind,pid,rev)
          and type(record["revision"]) is int,"archive_identity")
    p.valid_drop_id(orig["file_id"]);p.valid_rev(orig["rev"]);p.valid_sha(record["digest"])
    recorded=p.utc(record["recorded_at"])
    p.req(p.metadata_time(orig["server_modified"])<=recorded,"archive_time")
    if state=="received":
        p.req(record["digest_kind"]=="canonical_post" and record["reason"]=="validated","archive_record")
    else:
        p.req(record["digest_kind"]=="normalized_extraction_sha256" and record["reason"] in INVALID,"archive_record")
    path=record_path(role,kind,pid,rev,state)
    p.req(expected_path is None or expected_path==path,"archive_record_path")
    return path

def _record(source,role,digest,state,reason,at):
    kind,pid,rev=parts(source["path"],role)
    record={"schema_version":2,"state":state,"recipient":role,"kind":kind,
            "post_id":pid,"revision":rev,"source":source,
            "digest_kind":"canonical_post" if state=="received" else "normalized_extraction_sha256",
            "digest":digest,"reason":reason,"recorded_at":at}
    path=check_record_shape(record,role)
    return {"path":path,"receipt":record}

def receive_record(v,role,at,now,*,previous=None,reply_target=None):
    """Validated source and relation, not a report/answer/dispatch receipt."""
    h=v["header"]
    p.req("current_source" not in v and h["recipient"]==role and v["source"]["path"]==p.inbox_path(role,h["kind"],h["post_id"],h["revision"]),"archive_role")
    p.req(p.utc(at)<=now.astimezone(p.UTC),"archive_time")
    p.req(v["content_sha256"]==p.digest_post(h,v["body"]),"archive_identity")
    p.verify_previous(v,previous);p.verify_reply(v,reply_target)
    return _record(v["source"],role,v["content_sha256"],"received","validated",at)

def classify(raw,source,role,now,*,previous_evaluation_at=None):
    try:
        # Expiration is not invalidity; also keep claimed future time pending.
        p.validate_post(raw,source,source,now,expected_recipient=role,
                        previous_evaluation_at=previous_evaluation_at,historical=True)
    except p.IntakeError as e:
        if e.code in INVALID:return e.code
        return None
    return None

def reject_record(snapshot,role,at,now,*,previous_evaluation_at=None):
    raw,source,_=c.capture(snapshot,role,"inbox")
    p.req(p.utc(at)<=now.astimezone(p.UTC),"archive_time")
    reason=classify(raw,source,role,now,previous_evaluation_at=previous_evaluation_at)
    p.req(reason is not None,"not_objectively_invalid")
    return _record(source,role,hashlib.sha256(raw).hexdigest(),"rejected",reason,at)

def read_record(snapshot,role,now):
    """Only an actual captured official readback may enter a move plan."""
    m=c.metadata(snapshot["before"],role,"receipts")
    raw,source,_=c.capture_receipt(snapshot,role,m["path"])
    record=p.parse(raw)
    check_record_shape(record,role,expected_path=source["path"])
    p.req(p.utc(record["recorded_at"])<=p.metadata_time(source["server_modified"])
          <=now.astimezone(p.UTC),"archive_time")
    return record

def verify_snapshot(snapshot,record,role,box,now,*,previous_evaluation_at=None,historical=True):
    """Original source identity is permanent; current move metadata separate."""
    raw,current,_=c.capture(snapshot,role,box)
    orig=record["source"];h=record
    expected=path_for(role,h["kind"],h["post_id"],h["revision"],box)
    p.req(current["path"]==expected and current["file_id"]==orig["file_id"],"archive_identity")
    if box=="inbox":
        p.req(current==orig,"archive_source_changed")
    else:
        # Dropbox may return new revision/time on move. Exact old ID + digest
        # and stable new path/readback are required; don't fabricate old rev.
        p.req(p.metadata_time(orig["server_modified"])<=p.metadata_time(current["server_modified"])
              <=now.astimezone(p.UTC),"archive_time")
    if record["state"]=="rejected":
        p.req(hashlib.sha256(raw).hexdigest()==record["digest"],"archive_digest")
        p.req(classify(raw,orig,role,now,previous_evaluation_at=previous_evaluation_at)==record["reason"],"not_objectively_invalid")
        # Recheck invalidity from stable original identity, not intuition.
        return {"source":dict(orig),"current_source":current,"digest":record["digest"]}
    v=p.validate_post(raw,orig,orig,now,expected_recipient=role,
                      previous_evaluation_at=previous_evaluation_at,historical=historical)
    p.req(v["content_sha256"]==record["digest"],"archive_digest")
    if box!="inbox":
        v["current_source"]=current
    return v

def _observation(o,role,box,expected):
    p.req(type(o) is dict and o.get("state") in OBS,"archive_observation")
    p.keys(o,("path","state","snapshot") if o["state"]=="snapshot" else ("path","state"))
    p.req(o["path"]==expected,"archive_observation")
    c.check_path(expected,role,box)
    # A caller's verified NOT_FOUND evidence remains a caller responsibility.
    if o["state"]=="snapshot":
        p.req(c.metadata(o["snapshot"]["before"],role,box)["path"]==expected,"archive_observation")
    return o["state"]

def archive_plan(post,record_snapshot,*,role,now,destination,attempt,previous_evaluation_at=None):
    p.req(attempt in ATTEMPTS,"archive_attempt")
    r=read_record(record_snapshot,role,now)
    orig=verify_snapshot(post,r,role,"inbox",now,previous_evaluation_at=previous_evaluation_at)
    if r["state"]=="rejected":
        raw,source,_=c.capture(post,role,"inbox")
        p.req(classify(raw,source,role,now,previous_evaluation_at=previous_evaluation_at)==r["reason"],
              "not_objectively_invalid")
    dest=path_for(role,r["kind"],r["post_id"],r["revision"],r["state"])
    state=_observation(destination,role,r["state"],dest)
    result={"source_path":r["source"]["path"],"destination_path":dest,
            "file_id":r["source"]["file_id"],"original_source":r["source"],
            "digest_kind":r["digest_kind"],"digest":r["digest"]}
    # Recheck exact paths read-only even if a prior attempt may have succeeded.
    if attempt!="known_none" or state!="absent_verified":
        return {"state":"observe_only",**result}
    return {"state":"prepare_once",**result}

def archive_reconcile(record_snapshot,*,role,now,source,destination,previous_evaluation_at=None):
    r=read_record(record_snapshot,role,now)
    dest=path_for(role,r["kind"],r["post_id"],r["revision"],r["state"])
    a=_observation(source,role,"inbox",r["source"]["path"])
    b=_observation(destination,role,r["state"],dest)
    if a=="absent_verified" and b=="snapshot":
        v=verify_snapshot(destination["snapshot"],r,role,r["state"],now,
                          previous_evaluation_at=previous_evaluation_at)
        return {"state":"move_confirmed","source":r["source"],"current_source":v["current_source"],
                "digest_kind":r["digest_kind"],"digest":r["digest"]}
    if a=="snapshot" and b=="absent_verified":
        verify_snapshot(source["snapshot"],r,role,"inbox",now,previous_evaluation_at=previous_evaluation_at)
        return {"state":"still_inbox_observe_only"}
    if a=="snapshot" and b=="snapshot":return {"state":"conflict"}
    return {"state":"observe_only"}

def archived_post(snapshot,record_snapshot,role,now,*,previous_evaluation_at=None,historical=True):
    r=read_record(record_snapshot,role,now)
    p.req(r["state"]=="received","archive_state")
    return verify_snapshot(snapshot,r,role,"received",now,
                           previous_evaluation_at=previous_evaluation_at,historical=historical)

def outbound_lookup(*,role,kind,post_id,revision,observations):
    """Sender's exact identity only. No authorization to list/move other boxes."""
    p.req(role in p.ROLES,"archive_role")
    recipient="fumibato" if role=="hagoromo" else "hagoromo"
    p.keys(observations,("inbox","received","rejected"))
    states={}
    for box,obs in observations.items():
        expected=path_for(recipient,kind,post_id,revision,box)
        states[box]=_observation(obs,recipient,box,expected)
        if states[box]=="snapshot":
            # An occupied exact path is sufficient to prevent a duplicate;
            # cannot call it verified delivery from path occupancy.
            c.capture(obs["snapshot"],recipient,box)
    occupied=[k for k,v in states.items() if v=="snapshot"]
    if len(occupied)>1 or "conflict" in states.values(): result="conflict"
    elif len(occupied)==1:result="exists"
    elif all(v=="absent_verified" for v in states.values()):result="absent_verified"
    else:result="unknown"
    return {"observation":result,"paths":{b:path_for(recipient,kind,post_id,revision,b) for b in states}}
