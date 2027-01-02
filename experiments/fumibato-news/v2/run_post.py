"""V2 offline stdin/stdout front door. No external actions.
All snapshots are actual structuredContent supplied by the official plugin.
No input flag can confer live claim ownership or cause a send.
"""
import sys,json,datetime
import connector_v2 as c
import post_core as p
import daily_bridge as daily
import letter_policy as letters
import archive_policy as archive

def validated(snapshot,role,now,previous_evaluation_at=None,historical=False,receive_record=None):
    if receive_record is not None:
        return archive.archived_post(snapshot,receive_record,role,now,previous_evaluation_at=previous_evaluation_at,historical=historical)
    raw,b,a=c.capture(snapshot,role)
    return p.validate_post(raw,b,a,now,expected_recipient=role,previous_evaluation_at=previous_evaluation_at,historical=historical)

def receipt(snapshot,role,path):
    if snapshot is None:return None
    raw,b,_=c.capture_receipt(snapshot,role,path)
    return p.parse(raw)

def run(q):
    op=q["op"];role=q["role"]
    if op=="list":return c.scan_pages(q["pages"],role,q.get("box","inbox"))
    now=c.time(q["now"])
    prior_eval=q.get("previous_evaluation_at")
    if op=="outbound_lookup":
        return archive.outbound_lookup(role=role,kind=q["kind"],post_id=q["post_id"],revision=q["revision"],observations=q["observations"])
    if op=="archive_reject_record":
        return archive.reject_record(q["post"],role,q["at"],now,previous_evaluation_at=prior_eval)
    if op=="archive_plan":
        return archive.archive_plan(q["post"],q["archive_record"],role=role,now=now,destination=q["destination"],attempt=q["attempt"],previous_evaluation_at=prior_eval)
    if op=="archive_reconcile":
        return archive.archive_reconcile(q["archive_record"],role=role,now=now,source=q["source"],destination=q["destination"],previous_evaluation_at=prior_eval)
    if op=="letter_initiative_plan":
        return letters.plan_initiative(role=role,purpose=q["purpose"],purpose_key=q["purpose_key"],production_enabled=q["production_enabled"],within_scope=q["within_scope"],meaningful=q["meaningful"],observation=q["observation"],ledger=q["ledger"],outbound_observations=q.get("outbound_observations"),require_lookup=q.get("require_lookup",False))
    if op=="daily_status":return daily.daily_status(q.get("ready_record"),day=q["edition_date"],now=now,source_observation=q["source_observation"],cutoff_jst=q.get("cutoff_jst","08:30"))
    if op=="evening_status":return daily.evening_status(q.get("ready_record"),day=q["edition_date"],now=now,source_observation=q["source_observation"])
    # archive receipt creation explicitly permits old content, but not stale
    # report claims/autonomous replies. The historical flag stays true there.
    v=validated(q["post"],role,now,prior_eval,True if op=="archive_receive_record" else q.get("historical",False),q.get("receive_record"))
    if op=="source_diagnostics":
        return p.source_count_diagnostics(v)
    if op=="validate":
        if q.get("box") is not None:c.require(q["box"]==("received" if q.get("receive_record") is not None else "inbox"),"scope")
        return v
    previous=validated(q["previous"],role,now,q.get("previous_post_evaluation_at"),True,q.get("previous_receive_record")) if q.get("previous") is not None else None
    other="fumibato" if role=="hagoromo" else "hagoromo"
    target=validated(q["reply_target"],other,now,historical=True,receive_record=q.get("reply_target_receive_record")) if q.get("reply_target") is not None else None
    if op=="archive_receive_record":
        return archive.receive_record(v,role,q["at"],now,previous=previous,reply_target=target)
    if op=="letter_reply_plan":
        return letters.plan_reply(v,role=role,now=now,purpose=q["purpose"],production_enabled=q["production_enabled"],within_scope=q["within_scope"],meaningful=q["meaningful"],observation=q["observation"],ledger=q["ledger"],previous=previous,require_labels=q.get("require_labels",False),outbound_observations=q.get("outbound_observations"),require_lookup=q.get("require_lookup",False))
    if op in ("daily_ready","evening_ready"):
        p.req(p.utc(q["completed_at"])<=now,"future_completion")
        common={"day":q["edition_date"],"completed_at":q["completed_at"],"validator_ref":q["validator_ref"],"selected_item_ids":q["selected_item_ids"],"receipt_health":q["receipt_health"],"previous":previous}
        if op=="daily_ready":return daily.ready_record(v,**common,cutoff_jst=q.get("cutoff_jst","08:30"))
        return daily.evening_ready_record(v,**common,earlier_published_items=q["earlier_published_items"],shared_source_reviewed_item_ids=q.get("shared_source_reviewed_item_ids"))
    h=v["header"]
    def path(s):return p.receipt_path(role,h["kind"],h["post_id"],h["revision"],s)
    d=receipt(q.get("decision"),role,path("decision"))
    claim=receipt(q.get("claim"),role,path("claim"))
    ack=receipt(q.get("ack"),role,path("ack"))
    state=p.intake_decision(v,now=now,previous=previous,reply_target=target,decision=d,claim=claim,ack=ack)
    if op=="assess":return {"state":state}
    if op=="plan_decision":
        c.require(state=="prepare_decision","not_preparable")
        return {"path":path("decision"),"receipt":p.make_decision(v,q["action"],q["reason"],q["verification"],q["at"],selected_item_ids=q.get("selected_item_ids"))}
    if op=="plan_claim":
        c.require(state=="prepare_claim","not_preparable")
        return {"path":path("claim"),"receipt":p.make_claim(v,d,q["attempt_id"],q["at"])}
    if op=="plan_ack":
        # After confirmation from renderer/private actual ledger, or no-send processing.
        c.require(state in ("prepare_ack","observe_only") and (state=="prepare_ack" or claim is not None),"not_preparable")
        c.require(not v["historical"],"historical")
        return {"path":path("ack"),"receipt":p.make_ack(v,d,claim,q["at"])}
    raise c.BoundaryError("unknown_operation")

def main():
    try:
        raw=sys.stdin.buffer.read(4194305);c.require(len(raw)<=4194304,"input_too_large")
        q=json.loads(raw.decode("utf8"),object_pairs_hook=c._pairs)
        # Configuration is an explicit command-line option, never JSON input.
        args=sys.argv[1:]
        c.require(not args or (len(args) in (2,4) and args[0]=="--v21-effective-at"
                   and (len(args)==2 or args[2]=="--v22-effective-at")),"invalid_source_policy")
        cutoff=args[1] if args else None
        capacity=args[3] if len(args)==4 else None
        with p.source_policy(cutoff,capacity_effective_at=capacity):
            ans=run(q)
        print(json.dumps({"ok":True,"result":ans},ensure_ascii=False,allow_nan=False));return 0
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,UnicodeError,RecursionError) as ex:
        print(json.dumps({"ok":False,"error":getattr(ex,"code","invalid_input")}))
        return 2
if __name__=="__main__":raise SystemExit(main())
