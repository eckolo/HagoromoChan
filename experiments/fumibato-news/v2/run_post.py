"""V2 offline stdin/stdout front door. No external actions.
All snapshots are actual structuredContent supplied by the official plugin.
No input flag can confer live claim ownership or cause a send.
"""
import sys,json,datetime
import connector_v2 as c
import post_core as p
import daily_bridge as daily
import letter_policy as letters

def validated(snapshot,role,now,previous_evaluation_at=None,historical=False):
    raw,b,a=c.capture(snapshot,role)
    return p.validate_post(raw,b,a,now,expected_recipient=role,previous_evaluation_at=previous_evaluation_at,historical=historical)

def receipt(snapshot,role,path):
    if snapshot is None:return None
    raw,b,_=c.capture(snapshot,role,"receipts")
    c.require(b["path"]==path,"receipt_path")
    return p.parse(raw)

def run(q):
    op=q["op"];role=q["role"]
    if op=="list":return c.scan_pages(q["pages"],role,q.get("box","inbox"))
    now=c.time(q["now"])
    if op=="letter_initiative_plan":
        return letters.plan_initiative(role=role,purpose=q["purpose"],purpose_key=q["purpose_key"],production_enabled=q["production_enabled"],within_scope=q["within_scope"],meaningful=q["meaningful"],observation=q["observation"],ledger=q["ledger"])
    if op=="daily_status":return daily.daily_status(q.get("ready_record"),day=q["edition_date"],now=now,source_observation=q["source_observation"])
    v=validated(q["post"],role,now,q.get("previous_evaluation_at"),q.get("historical",False))
    if op=="validate":return v
    if op=="letter_reply_plan":
        previous=validated(q["previous"],role,now,historical=True) if q.get("previous") is not None else None
        return letters.plan_reply(v,role=role,now=now,purpose=q["purpose"],production_enabled=q["production_enabled"],within_scope=q["within_scope"],meaningful=q["meaningful"],observation=q["observation"],ledger=q["ledger"],previous=previous)
    if op=="daily_ready":
        previous=validated(q["previous"],role,now,historical=True) if q.get("previous") is not None else None
        return daily.ready_record(v,day=q["edition_date"],completed_at=q["completed_at"],validator_ref=q["validator_ref"],selected_item_ids=q["selected_item_ids"],receipt_health=q["receipt_health"],previous=previous)
    h=v["header"]
    def path(s):return p.receipt_path(role,h["kind"],h["post_id"],h["revision"],s)
    previous=validated(q["previous"],role,now,q.get("previous_post_evaluation_at"),True) if q.get("previous") is not None else None
    other="fumibato" if role=="hagoromo" else "hagoromo"
    target=validated(q["reply_target"],other,now,historical=True) if q.get("reply_target") is not None else None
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
        ans=run(q)
        print(json.dumps({"ok":True,"result":ans},ensure_ascii=False,allow_nan=False));return 0
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,UnicodeError,RecursionError) as ex:
        print(json.dumps({"ok":False,"error":getattr(ex,"code","invalid_input")}))
        return 2
if __name__=="__main__":raise SystemExit(main())
