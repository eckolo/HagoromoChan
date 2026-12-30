"""Offline front door: JSON stdin, JSON stdout, no external actions."""
import json,sys,datetime
import intake as n
import connector_snapshot as c

def capture(s,receipt=False):
    return c.capture_snapshot(s["before"],s["fetch"],s["after"],
        folder=c.RECEIPTS if receipt else c.EDITIONS,
        regex=c.NAME_RECEIPT if receipt else c.NAME_EDITION)

def edition(s,now):
    a=capture(s)
    return n.validate_edition(a["raw"],a["metadata"],a["metadata_after"],now)

def receipt(s,path):
    if s is None:return None
    a=capture(s,True)
    n.req(a["metadata"]["path"]==path,"receipt_conflict")
    return n.parse(a["raw"])

def run(q):
    op=q["op"]
    if op=="list":
        return c.scan_pages(q["pages"],q["folder"],datetime.date.fromisoformat(q["date"]))
    if op=="schedule":
        return c.schedule_state(c.utc_time(q["now"]),q["edition_found"])
    now=c.utc_time(q["now"])
    v=edition(q["edition"],now)
    if op=="validate":return v
    e=v["edition"];day=e["edition_date"];rev=e["revision"]
    previous=edition(q["previous"],now) if q.get("previous") is not None else None
    pd=receipt(q.get("previous_decision"),n.decision_path(day,rev-1)) if previous else None
    dp=n.decision_path(day,rev)
    d=receipt(q.get("decision"),dp)
    if op=="plan_decision":
        n.req(n.intake_decision(v,previous=previous,previous_decision=pd,decision=d)=="prepare_decision","not_preparable")
        return {"path":dp,"receipt":n.make_decision(v,q["items"],q["at"])}
    item=q.get("item_id")
    claim=receipt(q.get("claim"),n.claim_path(day,rev,item)) if item else None
    sent=receipt(q.get("sent"),n.sent_path(day,rev,item)) if item else None
    state=n.intake_decision(v,previous=previous,previous_decision=pd,decision=d,item_id=item,claim=claim,sent=sent)
    if op=="assess":return {"state":state}
    if op=="plan_claim":
        n.req(state=="prepare_claim","not_preparable")
        return {"path":n.claim_path(day,rev,item),"receipt":n.make_claim(v,d,item,q["attempt_id"],q["at"])}
    if op=="plan_sent":
        n.req(state=="observe_only","not_preparable")
        # Only after existing private SSP ledger confirms actual delivery.
        return {"path":n.sent_path(day,rev,item),"receipt":n.make_sent(v,d,item,claim,q["at"])}
    raise n.IntakeError("unknown_operation")

def main():
    try:
        raw=sys.stdin.buffer.read(4194305)
        n.req(len(raw)<=4194304,"input_too_large")
        q=json.loads(raw.decode("utf-8"),object_pairs_hook=n.obj_pairs,parse_constant=n.no_float)
        ans=run(q)
        print(json.dumps({"ok":True,"result":ans},ensure_ascii=False,allow_nan=False))
        return 0
    except (n.IntakeError,c.BoundaryError) as ex:
        print(json.dumps({"ok":False,"error":ex.code}));return 2
    except (ValueError,KeyError,TypeError,UnicodeError,RecursionError,OverflowError):
        print('{"ok":false,"error":"invalid_input"}');return 2
if __name__=="__main__":raise SystemExit(main())
