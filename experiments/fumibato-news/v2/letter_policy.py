"""Pure prospective letter guard; no mailbox or send I/O.
An actual live invocation must separately verify formal acceptance/stopped
trials, owner-approved topic, complete official lookup, its own outbound
ledger and create-only permission. Caller flags are not authority.
"""
import datetime as dt
import uuid
import archive_policy as archive
import post_core as p

NS=uuid.UUID("ca1c38aa-97c5-4ec0-8afb-4534cbbd12fc")
PURPOSES=("newspaper_quality","relevant_public_information")
OBS=("absent_verified","exists","unknown","conflict")
LEDGER=("known_none","prepared","attempted","confirmed","unknown","unavailable")

def reply_id(v,role):
    h=v["header"]
    p.req(h["kind"]=="letter" and h["recipient"]==role and role in p.ROLES,"letter_role")
    # One prospective reply per logical inbound letter, across revisions.
    return str(uuid.uuid5(NS,"reply:"+role+":"+h["sender"]+":"+h["post_id"]))

def initiative_id(role,purpose,purpose_key):
    p.req(role in p.ROLES and purpose in PURPOSES,"letter_scope")
    p.valid_sha(purpose_key)
    # Purpose key is canonical hash of public topic / evidence / exact
    # intended objective (not private conversation or personal identity).
    return str(uuid.uuid5(NS,"initiative:"+role+":"+purpose+":"+purpose_key))

def boundary(*,production_enabled,within_scope,meaningful,observation,ledger):
    p.req(type(production_enabled) is bool and type(within_scope) is bool and type(meaningful) is bool,"letter_input")
    p.req(observation in OBS and ledger in LEDGER,"letter_input")
    if not production_enabled:return "hold_trial"
    if not within_scope:return "hold_scope"
    if not meaningful:return "no_reply"
    if observation!="absent_verified" or ledger!="known_none":return "observe_only"
    return "prepare_once"

def labels(v):
    """Strict first-line human-readable labels, no change to V2 header.
    Historic unlabeled originals remain readable. None means not declared;
    malformed partial labels raise rather than assume reply permission.
    """
    lines=v["body"].split("\n")
    indicator=("種別：","返信：","回答期限：")
    if not lines[0].startswith(indicator):
        return None
    p.req(len(lines)>=2 and lines[0].startswith("種別：") and lines[1].startswith("返信："),"letter_labels")
    kind=lines[0][len("種別："):]
    obligation=lines[1][len("返信："):]
    p.req(kind in ("連絡","質問","依頼","回答") and obligation in ("要返信","返信不要"),"letter_labels")
    deadline=None
    if len(lines)>=3 and lines[2].startswith("回答期限："):
        value=lines[2][len("回答期限："):]
        if value!="なし":
            deadline=p.utc(value)
            p.req(p.utc(v["header"]["created_at"])<=deadline,"letter_labels")
    return {"type":kind,"reply_required":obligation=="要返信",
            "deadline":deadline.isoformat(timespec="seconds").replace("+00:00","Z") if deadline else None}

def _lookup(role,rid,observation,observations,require_lookup=False):
    p.req(type(require_lookup) is bool,"letter_input")
    if observations is None:
        if not require_lookup:return observation,None
        recipient="fumibato" if role=="hagoromo" else "hagoromo"
        return "unknown",{b:archive.path_for(recipient,"letter",rid,1,b) for b in ("inbox","received","rejected")}
    info=archive.outbound_lookup(role=role,kind="letter",post_id=rid,revision=1,observations=observations)
    return info["observation"],info["paths"]

def plan_reply(v,*,role,now,purpose,production_enabled,within_scope,meaningful,observation,ledger,previous=None,require_labels=False,outbound_observations=None,require_lookup=False):
    rid=reply_id(v,role);h=v["header"]
    p.req(isinstance(now,dt.datetime) and now.tzinfo is not None,"timestamp")
    p.verify_previous(v,previous)
    p.req(type(require_labels) is bool,"letter_input")
    # Replies are terminal by default: a reply cannot trigger an automatic
    # reply, even if its content requests one. New independent meaningful
    # initiatives are subject to the separate purpose/ledger guard.
    if h["reply_to"] is not None:return {"state":"no_reply_to_reply"}
    if v["historical"] or not (p.utc(h["created_at"])<=now.astimezone(p.UTC)<=p.utc(h["created_at"])+p.LETTER_MAX_AGE):
        return {"state":"hold_expired"}
    p.req(purpose in PURPOSES,"letter_scope")
    try:declared=labels(v)
    except p.IntakeError:return {"state":"hold_labels"}
    if declared is None and require_labels:return {"state":"hold_labels"}
    if declared:
        if declared["deadline"] and now.astimezone(p.UTC)>p.utc(declared["deadline"]):return {"state":"hold_expired"}
        if not declared["reply_required"] or declared["type"]=="回答":return {"state":"no_reply"}
    observation,paths=_lookup(role,rid,observation,outbound_observations,require_lookup)
    status=boundary(production_enabled=production_enabled,within_scope=within_scope,
        meaningful=meaningful,observation=observation,ledger=ledger)
    if status=="observe_only":return {"state":status,"post_id":rid,"path":p.inbox_path(h["sender"],"letter",rid,1),**({"lookup_paths":paths} if paths else {})}
    if status!="prepare_once":return {"state":status}
    # A plan provides only stable identity. Never permits duplicate writes.
    # Body / exact create timestamp committed privately before tool call.
    return {"state":"prepare_once","post_id":rid,"revision":1,
            "sender":role,"recipient":h["sender"],"reply_to":{"post_id":h["post_id"],"revision":h["revision"]},
            "path":p.inbox_path(h["sender"],"letter",rid,1)}

def plan_initiative(*,role,purpose,purpose_key,production_enabled,within_scope,meaningful,observation,ledger,outbound_observations=None,require_lookup=False):
    rid=initiative_id(role,purpose,purpose_key)
    observation,paths=_lookup(role,rid,observation,outbound_observations,require_lookup)
    status=boundary(production_enabled=production_enabled,within_scope=within_scope,
        meaningful=meaningful,observation=observation,ledger=ledger)
    other="hagoromo" if role=="fumibato" else "fumibato"
    if status=="observe_only":return {"state":status,"post_id":rid,"path":p.inbox_path(other,"letter",rid,1),**({"lookup_paths":paths} if paths else {})}
    if status!="prepare_once":return {"state":status}
    return {"state":"prepare_once","post_id":rid,"revision":1,"sender":role,
            "recipient":other,"reply_to":None,"path":p.inbox_path(other,"letter",rid,1)}
