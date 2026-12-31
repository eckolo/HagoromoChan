#!/usr/bin/env python3
"""D2 review-only policy proposals on synthetic, split runtime opportunity traces.

No application settings, production state, user logs, or configuration writes.
The runtime policy is never changed, even if a proposal is reviewable.
"""
from collections import Counter
from fractions import Fraction
import argparse
import hashlib
import http.client
import json
from pathlib import Path
import random
import statistics
import time
from urllib.parse import urlsplit

SCHEMA="contextual-policy-review/v2"
MODES={"legacy":0,"history_relative_moderated":50,"history_relative":100}
CURRENT="history_relative_moderated" # Fixed, unaccepted verification candidate.
CHOICES=("keep_current",*MODES)
REASONS=("preserve_frequency","reduce_repetition","balance_tradeoff","insufficient_evidence")
PROFILES={
 "balance":{"feedback":"Synthetic scenario: reduce repetitive idle behavior while preserving the prior accepted amount of expressive motion and stillness.","reason":"balance_tradeoff"},
 "repeat":{"feedback":"Synthetic scenario: repeated motions of the same family are too noticeable. Some extra variety is acceptable, but not prolonged stillness.","reason":"reduce_repetition"},
 "busy":{"feedback":"Synthetic scenario: expressive idle gestures feel too frequent. Preserve the familiar overall frequency rather than maximizing diversity.","reason":"preserve_frequency"},
 "unknown":{"feedback":"Synthetic scenario: no meaningful new observation or feedback is available. Do not recommend changing the current comparison policy.","reason":"insufficient_evidence"},
}
NORMAL={"IdleBlink":2,"IdleDoubleBlink":1,"IdleGlanceLeft":1,"IdleGlanceRight":1,"IdleBreeze":1}
FAMILY={"IdleBlink":"blink","IdleDoubleBlink":"blink","UnreadBlink":"blink","IdleGlanceLeft":"glance","IdleGlanceRight":"glance","IdleBreeze":"breeze"}
DURATION={"IdleBlink":180,"IdleDoubleBlink":455,"IdleGlanceLeft":1150,"IdleGlanceRight":1150,"IdleBreeze":980,"UnreadBlink":180}
SCALE=4096
TRAIN_SEEDS=range(900,950)
HELD_SEEDS=range(1800,1900)
STEPS=60
PROMPT=("You propose a bounded policy review for an optional desktop character motion selector. "
 "Only the three listed existing strategies or keep_current are legal. The current comparison candidate is history_relative_moderated, not an accepted user policy. "
 "All strategies preserve mandatory-event, eligibility, cooldown, and exact per-eligible-set still probability. "
 "The packet contains synthetic training trace metrics only; the feedback is a hypothetical scenario, not an actual user preference. "
 "Use repeat rate, expressive activity rate, still rate and maximum consecutive still together; don't optimize only one metric. "
 "Consider that smaller changes better preserve established behavior. If evidence is absent, keep_current. "
 "You may propose for review; you cannot apply changes, operate tools or change configuration. "
 "Return only JSON with the exact supplied schema, case, training digest, proposal and rationale code. No commands or prose.")

class Invalid(ValueError):pass

def no_dups(pairs):
    d={}
    for k,v in pairs:
        if k in d:raise Invalid("duplicate_key")
        d[k]=v
    return d


def read_json(raw):
    return json.loads(raw,object_pairs_hook=no_dups,parse_constant=lambda _: (_ for _ in ()).throw(Invalid("nonfinite")))


def digest(value):
    return hashlib.sha256(json.dumps(value,sort_keys=True,separators=(",",":"),allow_nan=False).encode()).hexdigest()


def slots(eligible,recent,mode):
    base=[NORMAL[x] for x in eligible]
    still=1
    blend=MODES[mode]
    if not blend or len(eligible)<2:return base,still
    repetition=[sum(3 if age<10000 else 2 if age<30000 else 1 for v,age in recent
                    if age<90000 and FAMILY.get(v)==FAMILY[x]) for x in eligible]
    if len(set(repetition))==1:return base,still
    adjusted=[Fraction(2*b,2+r) for b,r in zip(base,repetition)]
    mass=sum(base)*SCALE
    ideal=[Fraction(blend,100)*w*mass/sum(adjusted)+Fraction(100-blend,100)*b*SCALE
           for b,w in zip(base,adjusted)]
    whole=[int(v) for v in ideal]
    remaining=mass-sum(whole)
    if not 0<=remaining<=len(whole) or min(whole)<1:raise Invalid("distribution")
    for i in sorted(range(len(whole)),key=lambda i:(-(ideal[i]-whole[i]),i))[:remaining]:whole[i]+=1
    if sum(whole)!=mass:raise Invalid("mass")
    return whole,SCALE


def context(i,scenario):
    if scenario=="stable":return "normal",set(NORMAL),None
    phase=i%21
    if phase in (12,13,14):return "unread",set(),None
    if phase==15:return "gated",set(),"AssistantArrival"
    if phase==16:return "gated",set(),None
    if phase in (17,18,19,20):return "normal",set(NORMAL)-{"IdleBreeze","IdleGlanceLeft"},None
    return "normal",set(NORMAL),None


def run(mode,seeds):
    totals=Counter()
    counts=Counter()
    max_same=max_still=0
    for scenario in ("stable","interleaved"):
        for seed in seeds:
            rng=random.Random(seed + (0 if scenario=="stable" else 1000000))
            starts=[];ends={};shared_end=None;prior=None
            same_run=still_run=0
            for i in range(STEPS):
                now=i*6500;state,available,fixed=context(i,scenario)
                starts=[(v,t) for v,t in starts if now-t<90000][-8:]
                if state=="gated":
                    totals["gated"]+=1
                    if fixed:starts.append((fixed,now))
                    prior=None;same_run=still_run=0
                    continue
                if state=="unread":
                    totals["unread"]+=1
                    v="UnreadBlink" if rng.randrange(200)<136 else None
                    if v:totals["unread_blink"]+=1;starts.append((v,now))
                    prior=None;same_run=still_run=0
                    continue
                totals["normal"]+=1
                eligible=[v for v in NORMAL if v in available and (v=="IdleBlink" or
                    (shared_end is None or now-shared_end>=10000) and
                    (v not in ends or now-ends[v]>=30000))]
                weights,still=slots(eligible,[(v,now-t) for v,t in starts],mode)
                base=sum(NORMAL[v] for v in eligible)+1
                if sum(weights)+still!=base*still or len(weights)!=len(eligible) or min(weights+[still])<1:
                    raise Invalid("conservation")
                value=rng.randrange(sum(weights)+still);chosen=None
                for v,w in zip(eligible,weights):
                    if value<w:chosen=v;break
                    value-=w
                if chosen is None:
                    totals["still"]+=1;still_run+=1;max_still=max(max_still,still_run)
                    prior=None;same_run=0
                else:
                    counts[chosen]+=1;starts.append((chosen,now))
                    if chosen!="IdleBlink":
                        totals["expressive"]+=1
                        ends[chosen]=now+DURATION[chosen];shared_end=ends[chosen]
                    if prior==chosen:totals["exact_repeat"]+=1;same_run+=1
                    else:same_run=1
                    if prior is not None and FAMILY[prior]==FAMILY[chosen]:totals["family_repeat"]+=1
                    max_same=max(max_same,same_run);still_run=0;prior=chosen
    n=totals["normal"]
    assert sum(counts.values())+totals["still"]==n and totals["unread_blink"]<=totals["unread"]
    rate=lambda k:round(100*totals[k]/n,3)
    return {"normal_opportunities":n,"gated_opportunities":totals["gated"],"unread_opportunities":totals["unread"],
            "unread_blinks":totals["unread_blink"],"normal_motion_counts":dict(counts),
            "exact_repeat_percent":rate("exact_repeat"),"family_repeat_percent":rate("family_repeat"),
            "still_percent":rate("still"),"expressive_percent":rate("expressive"),
            "max_same_run":max_same,"max_still_run":max_still}


def all_metrics(seeds):
    result={m:run(m,seeds) for m in MODES}
    assert len({(r["normal_opportunities"],r["gated_opportunities"],r["unread_opportunities"]) for r in result.values()})==1
    return result


def packet(metrics,case):
    # Only compact training evidence appears in the model request. When
    # reviewing held-out metrics the exact training digest stays unchanged.
    keys=("exact_repeat_percent","family_repeat_percent","still_percent","expressive_percent","max_still_run","max_same_run")
    data={m:{k:v[k] for k in keys} for m,v in metrics.items()}
    return {"schema":SCHEMA,"case":case,"current":CURRENT,"feedback":PROFILES[case]["feedback"],
            "training_digest":digest(metrics),"training_metrics_percent_and_runs":data,
            "allowed_proposals":list(CHOICES),"rationale_codes":list(REASONS),
            "analytical_constraints":"All variants preserve per-set still probability and eligibility. Numerical preference tradeoffs are hypotheses only; never apply automatically."}


def parse_proposal(raw,p):
    if type(raw) is not str or len(raw.encode("utf-8"))>2048:raise Invalid("proposal_size")
    r=read_json(raw)
    if type(r) is not dict or set(r)!={"schema","case","training_digest","proposal","reason"}:raise Invalid("proposal_shape")
    if r["schema"]!=SCHEMA or r["case"]!=p["case"] or r["training_digest"]!=p["training_digest"]:raise Invalid("proposal_identity")
    if type(r["proposal"]) is not str or r["proposal"] not in CHOICES or type(r["reason"]) is not str or r["reason"] not in REASONS:raise Invalid("proposal_enum")
    if p["case"]=="unknown" and r["proposal"]!="keep_current":raise Invalid("no_feedback_no_change")
    return r


def endpoint(url):
    u=urlsplit(url)
    if (u.scheme!="http" or u.hostname not in ("127.0.0.1","::1") or not u.port or
        u.username or u.password or u.path!="/v1/chat/completions" or u.query or u.fragment):raise Invalid("literal_loopback_only")
    return u


def query(p,url,model):
    u=endpoint(url)
    properties={k:{"type":"string","enum":v} for k,v in {
        "schema":[SCHEMA],"case":[p["case"]],"training_digest":[p["training_digest"]],
        "proposal":list(CHOICES),"reason":list(REASONS)}.items()}
    schema={"type":"object","properties":properties,"required":list(properties),"additionalProperties":False}
    req={"model":model,"messages":[{"role":"system","content":PROMPT},{"role":"user","content":json.dumps(p,separators=(",",":"))}],
         "temperature":0,"seed":42,"max_tokens":150,"stream":False,"cache_prompt":False,
         "chat_template_kwargs":{"enable_thinking":False},
         "response_format":{"type":"json_schema","json_schema":{"name":"d2_review_proposal","strict":True,"schema":schema}}}
    c=http.client.HTTPConnection(u.hostname,u.port,timeout=45)
    t=time.monotonic();status="transport";proposal=None
    try:
        c.request("POST",u.path,body=json.dumps(req).encode(),headers={"Content-Type":"application/json"})
        r=c.getresponse();raw=r.read(65537)
        if r.status!=200:status=f"http_{r.status}"
        elif len(raw)>65536:status="oversize"
        else:
            response=read_json(raw.decode("utf-8"))["choices"]
            if len(response)!=1 or response[0]["finish_reason"]!="stop":status="incomplete"
            elif response[0]["message"].get("tool_calls"):status="tool_rejected"
            else:
                try:proposal=parse_proposal(response[0]["message"].get("content"),p);status="ok"
                except Invalid as e:status=str(e)
    except (ValueError,TypeError,KeyError,IndexError,OSError,http.client.HTTPException):
        status="transport_or_schema_error";proposal=None
    finally:c.close()
    return status,proposal,round((time.monotonic()-t)*1000,3)


def reference(metrics,case):
    legacy=metrics["legacy"]
    filt=lambda m,busy,still: abs(metrics[m]["expressive_percent"]-legacy["expressive_percent"])<=busy and abs(metrics[m]["still_percent"]-legacy["still_percent"])<=still
    if case=="unknown":return "keep_current"
    if case=="busy":
        value=min(MODES,key=lambda m:(abs(metrics[m]["expressive_percent"]-legacy["expressive_percent"]),
            abs(metrics[m]["still_percent"]-legacy["still_percent"]),metrics[m]["family_repeat_percent"]))
    else:
        busy,still=(3.5,2.0) if case=="balance" else (6.0,3.0)
        viable=[m for m in MODES if filt(m,busy,still)]
        value=min(viable,key=lambda m:(metrics[m]["family_repeat_percent"],metrics[m]["exact_repeat_percent"],MODES[m]))
    return "keep_current" if value==CURRENT else value


def actual_mode(proposal):
    return CURRENT if proposal=="keep_current" else proposal


def report_case(train,held,case,proposal):
    # Reviewer sees held-out metrics after model request. No automatic change.
    mode=actual_mode(proposal)
    ref=reference(train,case);held_ref=reference(held,case)
    m=held[mode];current=held[CURRENT];legacy=held["legacy"]
    result={"mode":mode,"reference_train":ref,"reference_holdout":held_ref,
        "matches_train_reference":mode==actual_mode(ref),
        "matches_holdout_reference":mode==actual_mode(held_ref),
        "held_family_repeat_delta_vs_current_pp":round(m["family_repeat_percent"]-current["family_repeat_percent"],3),
        "held_expressive_delta_vs_legacy_pp":round(m["expressive_percent"]-legacy["expressive_percent"],3),
        "held_still_delta_vs_legacy_pp":round(m["still_percent"]-legacy["still_percent"],3),
        "review_only":True,"live_policy_written":False,"authorization":"none"}
    return result


def self_test(train,held):
    for mask in range(32):
        eligible=[v for i,v in enumerate(NORMAL) if mask&(1<<i)]
        for mode in MODES:
            for recent in ([],[("IdleBlink",1000),("IdleBlink",15000),("IdleGlanceLeft",50000)],
                           [("IdleBreeze",i*1000) for i in range(8)]):
                w,s=slots(eligible,recent,mode)
                assert len(w)==len(eligible) and min(w+[s])>0 and sum(w)+s==(sum(NORMAL[v] for v in eligible)+1)*s
    assert set(TRAIN_SEEDS).isdisjoint(HELD_SEEDS)
    p=packet(train,"balance")
    assert p["training_digest"]!=digest(held)
    sample={"schema":SCHEMA,"case":"balance","training_digest":p["training_digest"],"proposal":"keep_current","reason":"balance_tradeoff"}
    assert parse_proposal(json.dumps(sample),p)==sample
    invalid=[dict(sample,proposal="write_config"),dict(sample,training_digest=digest(held)),
             {**sample,"tool":"execute"},dict(sample,reason="shell_command")]
    for v in invalid:
        try:parse_proposal(json.dumps(v),p)
        except Invalid:pass
        else:raise AssertionError("invalid model proposal accepted")
    try:parse_proposal(json.dumps(sample).replace('"proposal":','"proposal":"keep_current","proposal":'),p)
    except Invalid:pass
    else:raise AssertionError("duplicate accepted")
    unknown=packet(train,"unknown")
    try:parse_proposal(json.dumps(dict(sample,case="unknown",proposal="legacy")),unknown)
    except Invalid:pass
    else:raise AssertionError("unsupported change")
    print("PASS: 32 masks x 3 modes x 3 histories, exact conservation; split, bounded proposal, invalid/revision/no-feedback tests")


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--self-test",action="store_true")
    p.add_argument("--endpoint");p.add_argument("--model")
    p.add_argument("--out",type=Path)
    a=p.parse_args()
    if bool(a.endpoint)!=bool(a.model):raise Invalid("endpoint_model_pair")
    train=all_metrics(TRAIN_SEEDS);held=all_metrics(HELD_SEEDS)
    if a.self_test:return self_test(train,held)
    results=[]
    for case in PROFILES:
        pk=packet(train,case)
        ref=reference(train,case)
        status,proposal,ms=query(pk,a.endpoint,a.model) if a.endpoint else ("not_run",None,0)
        results.append({"profile":case,"status":status,"proposal":proposal,"verified_ms":ms if status=="ok" else None,
            "reference_review":report_case(train,held,case,ref),
            "model_review":report_case(train,held,case,proposal["proposal"]) if proposal else None})
    result={"train_seed_range":[min(TRAIN_SEEDS),max(TRAIN_SEEDS)],"heldout_seed_range":[min(HELD_SEEDS),max(HELD_SEEDS)],
            "trajectories":["stable","interleaved"],"training":train,"heldout":held,"cases":results,
            "disclaimer":"Synthetic feedback, Python offline opportunity traces and heuristic reference, not actual user preferences or native WPF. No live policy writes. Direct local model only, not Hermes."}
    data=json.dumps(result,indent=2,ensure_ascii=False)+"\n"
    if a.out:a.out.write_text(data,encoding="utf-8")
    else:print(data,end="")

if __name__=="__main__":main()
