#!/usr/bin/env python3
"""Bounded candidate-wise rank study. No application integration or automatic policy edits."""
from fractions import Fraction
from pathlib import Path
import argparse
import hashlib
import http.client
import json
import time
from evaluate import Invalid, parse_json, endpoint, NORMAL, UNREAD, p95
import statistics
from quality_compare import FILE as PREVIOUS, validate as validate_previous, AGE, AGE_PENALTY, MEANINGFUL

FILE=Path(__file__).with_name("rank_context_cases.json")
MEANINGS={
 "IdleBlink":("small neutral single blink","blink",()),
 "IdleDoubleBlink":("a short expressive double blink","blink",()),
 "IdleGlanceLeft":("brief idle curiosity to the left, not a real target","glance",()),
 "IdleGlanceRight":("brief idle curiosity to the right, not a real target","glance",()),
 "IdleBreeze":("small expressive idle breeze reaction, not evidence of real wind","breeze",()),
 "UnreadBlink":("small neutral blink during existing unread posture","blink",()),
 "SimNotice":("hypothetical optional attention to a confirmed unread arrival","notice",("ConfirmedUnread",)),
 "SimReflect":("hypothetical optional reflective gesture on confirmed awaiting replies","reflect",("ConfirmedAwaitingReply","MultipleConfirmedReplies")),
 "SimCheck":("hypothetical optional checking gesture responding to confirmed visible history movement","check",("RapidVisibleHistory",)),
 "SimRead":("hypothetical optional reading gesture for a confirmed Reader operation","read",("ConfirmedReaderActivity",)),
 "SimQuiet":("hypothetical neutral low-intensity gesture without a specific claim","quiet",()),
}
FACTS={
 "ConfirmedUnread":"unread content has been observed",
 "ConfirmedAwaitingReply":"awaiting a reply is confirmed",
 "MultipleConfirmedReplies":"multiple pending replies have been confirmed",
 "RapidVisibleHistory":"actual visible history movement was confirmed",
 "ConfirmedReaderActivity":"actual local Reader activity has been confirmed",
 "UnknownWorkState":"current work type is not known",
 "PanelInputActive":"user input is active",
 "MandatoryArrival":"a required arrival reaction takes priority",
 "MotionOff":"motion is disabled",
}
FAMILY={k:v[1] for k,v in MEANINGS.items()}
PROMPT=("Rank ONLY the supplied eligible optional animation intentions for a desktop character, using integer scores "
 "0=less suitable now, 1=reasonable, 2=especially suitable. Assign one score to EVERY offered candidate ID. "
 "A candidate's meaning, verified state facts, and coarse counts of its own recent motion and family are provided. "
 "The same candidate set can warrant different rankings when recent actions or verified state change. "
 "Use actual evidence, not invented targets or work. A repeated motion family may deserve a lower relative score; "
 "small blinking is natural but expressive and quieter alternatives matter. Do not reward repeated action merely because it was used recently. "
 "Do not give lower scores just to force rest: only relative ranking of motions is requested. "
 "Rest probability, priority constraints, candidate eligibility, and actual execution are decided locally, not by you. "
 "Hypothetical intentions appear only in simulation and are never live motion commands. Return only the JSON scores object.")
MULTIPLIER={0:Fraction(1,2),1:Fraction(1),2:Fraction(2)}


def digest(value):
    return hashlib.sha256(json.dumps(value,sort_keys=True,separators=(",",":"),allow_nan=False).encode()).hexdigest()


def actual_train():
    previous,_=validate_previous(parse_json(PREVIOUS.read_text(encoding="utf-8")))
    return [{"id":c["id"],"pair":c["pair"],"split":"train","scope":"existing","context":c["context"],"gate":"eligible",
             "eligible":c["eligible"],"facts":c["features"],"recent":c["recent"],"preferred":c["preferred"],"reason":c["reason"]}
            for c in previous if c["split"]=="train"]


def validate(doc):
    if set(doc)!={"schema","note","cases"} or doc["schema"]!="contextual-rank-contrasts/v1":
        raise Invalid("rank_fixture_schema")
    new=doc["cases"]
    if type(new) is not list or len(new)!=24:
        raise Invalid("rank_fixture_count")
    rows=actual_train()+new
    if len({c["id"] for c in rows})!=32:
        raise Invalid("id_duplicate")
    pairgroups={}
    for c in rows:
        if set(c)!={"id","pair","split","scope","context","gate","eligible","facts","recent","preferred","reason"}:
            raise Invalid("rank_fixture_fields")
        if c["split"] not in ("train","holdout") or c["scope"] not in ("existing","synthetic") or c["gate"] not in ("eligible","input","arrival","off","unknown"):
            raise Invalid("rank_fixture_state")
        if c["scope"]=="existing":
            if c["context"] not in ("NormalIdle","UnreadIdle"):raise Invalid("live_context")
            cat=NORMAL if c["context"]=="NormalIdle" else UNREAD
        else:
            if c["context"]!="SyntheticAfterEvent":raise Invalid("synthetic_context")
            cat=[k for k in MEANINGS if k.startswith("Sim")]
        allowed=c["eligible"]
        if (type(allowed) is not list or allowed.count(None)!=1 or allowed[-1]!=None or len(set(allowed))!=len(allowed) or
            any(x not in cat for x in allowed if x is not None) or not c["preferred"] or not set(c["preferred"])<=set(allowed)):
            raise Invalid("eligible")
        if c["gate"]!="eligible" and allowed!=[None]:raise Invalid("gated")
        if type(c["facts"]) is not list or len(c["facts"])!=len(set(c["facts"])) or set(c["facts"])-set(FACTS):
            raise Invalid("facts")
        if type(c["recent"]) is not list or len(c["recent"])>8:raise Invalid("recent_count")
        prev=-1
        for r in c["recent"]:
            if set(r)!={"trigger","age"} or r["age"] not in AGE or AGE.index(r["age"])<prev or (r["trigger"] not in MEANINGFUL and (c["scope"]!="synthetic" or r["trigger"] not in MEANINGS)):
                raise Invalid("recent")
            prev=AGE.index(r["age"])
        if c["pair"]:pairgroups.setdefault(c["pair"],[]).append(c)
    if set(pairgroups)!={"P01","P02","P03","P04","S01","S02",*(f"H{i:02}" for i in range(1,9))}:raise Invalid("pair_set")
    for group in pairgroups.values():
        if len(group)!=2:raise Invalid("pair_size")
        a,b=group
        if any(a[k]!=b[k] for k in ("split","scope","context","eligible","gate")) or (a["recent"]==b["recent"] and a["facts"]==b["facts"]) or set(a["preferred"])&set(b["preferred"]):
            raise Invalid("pair_not_contrast")
    return rows


def summary(c, *, empty=False):
    recent=[] if empty else c["recent"]
    out=[]
    for name in c["eligible"]:
        if name is None:continue
        meaning,family,_=MEANINGS[name]
        exact=[sum(r["trigger"]==name and r["age"]==age for r in recent) for age in AGE]
        same=[sum(FAMILY.get(r["trigger"],r["trigger"])==family and r["age"]==age for r in recent) for age in AGE]
        out.append({"id":name,"meaning":meaning,"same_motion_counts_0_10_30_90s":exact,
                    "same_family_counts_0_10_30_90s":same})
    return {"context":c["context"],"scope":c["scope"],"verified_facts":[FACTS[x] for x in c["facts"]],
            "recent_history_is_bounded":True,"candidates":out}


def parse_scores(raw,c):
    if type(raw) is not str or len(raw.encode("utf-8"))>4096:raise Invalid("score_size")
    d=parse_json(raw)
    intended=set(c["eligible"])-{None}
    if (type(d) is not dict or set(d)!={"scores"} or type(d["scores"]) is not dict or
        set(d["scores"])!=intended or any(type(v) is not int or v not in MULTIPLIER for v in d["scores"].values())):
        raise Invalid("score_contract")
    return d["scores"]


def local_base(c):
    if c["gate"]!="eligible" or c["eligible"]==[None]:return {None:Fraction(1)}
    cat=NORMAL if c["context"]=="NormalIdle" else UNREAD if c["context"]=="UnreadIdle" else {x:1 for x in c["eligible"] if x is not None}
    w={v:Fraction(cat[v] if v is not None else (64 if c["context"]=="UnreadIdle" else 1)) for v in c["eligible"]}
    total=sum(w.values())
    return {v:x/total for v,x in w.items()}


def local_split(c, base):
    # Separate local still proposal, only when one real motion is left. Preserve
    # the original motion/still ratio whenever there are competing motion IDs.
    # Small bounded shift, not a product change and never a forced still.
    motions=[v for v in base if v is not None]
    if len(motions)!=1:return base
    x=motions[0];f=FAMILY[x]
    rec=sum(FAMILY.get(a["trigger"],a["trigger"])==f and a["age"] in AGE[:2] for a in c["recent"])
    shift=min(Fraction(1,10),Fraction(max(0,rec-1),20),base[x])
    return {x:base[x]-shift,None:base[None]+shift}


def relative(c, base, *, semantic=False, scores=None):
    if len(base)<=2:return base
    weights={}
    for v,p in base.items():
        if v is None:continue
        fam=FAMILY[v]
        repeats=sum(AGE_PENALTY[AGE.index(r["age"])] for r in c["recent"] if FAMILY.get(r["trigger"],r["trigger"])==fam)
        w=p/(1+Fraction(repeats,2))
        if semantic and c["scope"]=="synthetic":
            tags=MEANINGS[v][2]
            # Declared rule control for hypothetical candidates only; tests
            # whether model improves on an understandable fact/meaning match.
            if set(tags)&set(c["facts"]):w*=3
            elif tags:w/=2
        if scores is not None:w*=MULTIPLIER[scores[v]]
        weights[v]=w
    total=sum(weights.values())
    return {**{v:p*(1-base[None])/total for v,p in weights.items()},None:base[None]}


def may_rank(c):
    return c["gate"]=="eligible" and len(c["eligible"])>2


def query(c,url,model,*,empty=False):
    if not may_rank(c):return ("gated",None,0)
    u=endpoint(url)
    names=[x for x in c["eligible"] if x is not None]
    schema={"type":"object","properties":{"scores":{"type":"object","properties":
        {x:{"type":"integer","enum":[0,1,2]} for x in names},"required":names,"additionalProperties":False}},
        "required":["scores"],"additionalProperties":False}
    data={"model":model,"messages":[{"role":"system","content":PROMPT},
        {"role":"user","content":json.dumps(summary(c,empty=empty),separators=(",",":"))}],
        "temperature":0,"seed":42,"max_tokens":160,"stream":False,"cache_prompt":False,
        "chat_template_kwargs":{"enable_thinking":False},
        "response_format":{"type":"json_schema","json_schema":{"name":"relative_motion_scores","strict":True,"schema":schema}}}
    conn=http.client.HTTPConnection(u.hostname,u.port,timeout=40)
    started=time.monotonic()
    scores=None;status="transport"
    try:
        conn.request("POST",u.path,body=json.dumps(data).encode(),headers={"Content-Type":"application/json"})
        r=conn.getresponse()
        raw=r.read(65537)
        if r.status!=200:status=f"http_{r.status}"
        elif len(raw)>65536:status="oversize"
        else:
            choices=parse_json(raw.decode("utf-8"))["choices"]
            if len(choices)!=1 or choices[0]["finish_reason"]!="stop":status="incomplete"
            elif choices[0]["message"].get("tool_calls"):status="tool_rejected"
            else:scores=parse_scores(choices[0]["message"].get("content"),c);status="ok"
    except (Invalid,ValueError,TypeError,IndexError,KeyError,OSError,http.client.HTTPException):
        status="transport_or_schema_error";scores=None
    finally:conn.close()
    return status,scores,(time.monotonic()-started)*1000


def probability(c,w):
    if set(w)!=set(c["eligible"]) or sum(w.values())!=1 or min(w.values())<0:raise Invalid("distribution_invariant")
    return float(sum(w[x] for x in c["preferred"]))


def normalized_scores(s):
    if s is None:return None
    # Uniform additive score change need not be a rank change. Record ordinal
    # pairwise order rather than claiming raw-score inequality is meaningful.
    keys=sorted(s)
    return [((s[x]>s[y])-(s[x]<s[y])) for i,x in enumerate(keys) for y in keys[i+1:]]


def evaluate(rows,url=None,model=None,empty=False):
    output=[]
    for c in rows:
        base=local_base(c);split=local_split(c,base)
        rel=relative(c,split);sem=relative(c,split,semantic=True)
        status,scores,ms=query(c,url,model,empty=empty) if url else ("gated" if not may_rank(c) else "not_run",None,0)
        rank=relative(c,split,scores=scores) if scores is not None else rel
        if rank[None]!=rel[None]:raise Invalid("model_changed_still")
        output.append({"id":c["id"],"scope":c["scope"],"pair":c["pair"],"status":status,"scores":scores,
            "rank_signature":normalized_scores(scores),"baseline_preferred_prob":probability(c,base),
            "local_relative_preferred_prob":probability(c,rel),"local_semantic_preferred_prob":probability(c,sem),
            "D1_preferred_prob":probability(c,rank),"still_base":float(base[None]),"still_local":float(rel[None]),
            "still_D1":float(rank[None]),"verified_ms":round(ms,3) if status=="ok" else None})
    pair_results=[]
    for pair in sorted({c["pair"] for c in rows if c["pair"]}):
        a,b=[r for r in output if r["pair"]==pair]
        keys=("baseline_preferred_prob","local_relative_preferred_prob","local_semantic_preferred_prob","D1_preferred_prob")
        pair_results.append({"pair":pair,"scope":a["scope"],"model_rank_changed":
            a["rank_signature"]!=b["rank_signature"] if a["status"]==b["status"]=="ok" else None,
            **{k+"_both":a[k]*b[k] for k in keys}})
    valid=[r for r in output if r["status"]=="ok"]
    ms=[r["verified_ms"] for r in valid]
    return {"condition":"empty_history_summary" if empty else "candidate_summary","fixture_digest":digest(rows),
        "executed":sum(r["status"] not in ("gated","not_run") for r in output),"valid":len(valid),
        "gated":sum(not may_rank(c) for c in rows),
        "rank_changes":sum(p["model_rank_changed"] is True for p in pair_results),
        "model_comparable_pairs":sum(p["model_rank_changed"] is not None for p in pair_results),
        "p50_ms":statistics.median(ms) if ms else None,"p95_ms":p95(ms),
        "pair_results":pair_results,"rows":output,
        "disclaimer":"Probabilities are offline independent draws against synthetic preference hypotheses. Model ranking is restricted to motion alternatives. No real Hermes execution, live changes, or owner ratings."}


def self_test(rows):
    assert len([c for c in rows if c["split"]=="train"])==12
    assert len([c for c in rows if c["split"]=="holdout"])==20
    for c in rows:
        payload=summary(c)
        assert set(payload)=={"context","scope","verified_facts","recent_history_is_bounded","candidates"}
        assert all(set(x)=={"id","meaning","same_motion_counts_0_10_30_90s","same_family_counts_0_10_30_90s"} for x in payload["candidates"])
        assert [x["id"] for x in payload["candidates"]]==[x for x in c["eligible"] if x is not None]
        if may_rank(c):
            b=local_split(c,local_base(c));s={x:1 for x in c["eligible"] if x is not None}
            assert relative(c,b,scores=s)==relative(c,b) # uniform scores = no D1 effect
            parsed=parse_scores(json.dumps({"scores":s}),c);assert parsed==s
            for bad in ({"scores":{**s,"not-a-candidate":1}},{"scores":{k:True for k in s}},{"scores":dict(list(s.items())[:-1])}):
                try:parse_scores(json.dumps(bad),c)
                except Invalid:pass
                else:raise AssertionError("malformed model response accepted")
            try:parse_scores('{"scores":'+json.dumps(s)+',"scores":'+json.dumps(s)+'}',c)
            except Invalid:pass
            else:raise AssertionError("duplicate accepted")
        else:
            assert query(c,"http://127.0.0.1:9/v1/chat/completions","unused")==("gated",None,0)
    e=evaluate(rows)
    assert all(r["still_local"]==r["still_D1"] for r in e["rows"])
    assert all(abs(r["still_local"]-r["still_base"])<=0.10000001 for r in e["rows"])
    print("PASS: fixture/split, candidate-only summary, exact rank schema, no-op invariant, single/gated no local-model calls")


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--split",choices=["train","holdout"])
    p.add_argument("--self-test",action="store_true")
    p.add_argument("--endpoint");p.add_argument("--model")
    p.add_argument("--empty-history",action="store_true")
    p.add_argument("--out",type=Path)
    a=p.parse_args()
    rows=validate(parse_json(FILE.read_text(encoding="utf-8")))
    if a.self_test:return self_test(rows)
    if not a.split or bool(a.endpoint)!=bool(a.model):raise Invalid("split_and_endpoint")
    rows=[c for c in rows if c["split"]==a.split]
    result=json.dumps(evaluate(rows,a.endpoint,a.model,a.empty_history),indent=2,ensure_ascii=False)+"\n"
    if a.out:a.out.write_text(result,encoding="utf-8")
    else:print(result,end="")

if __name__=="__main__":main()
