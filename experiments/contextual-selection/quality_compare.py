#!/usr/bin/env python3
"""Predeclared quality contrasts, distribution controls and optional local model measurements."""
from collections import Counter
from fractions import Fraction
import argparse
import http.client
import json
from pathlib import Path
import random
import statistics
import time
from evaluate import (NORMAL, UNREAD, FEATURES, Invalid, parse_json, parse_choice,
                      endpoint, p95)

FILE = Path(__file__).with_name("quality_cases.json")
AGE = ("WithinTenSeconds","WithinThirtySeconds","WithinNinetySeconds")
AGE_PENALTY = (3,2,1)
EXCLUDED = {"RestFallback","IdleBackground"}
MEANINGFUL = {"ConversationOpened","ConversationClosed","AssistantArrival","SendFailed","SendAccepted",
    "AppShutdown","InitialReady","MenuOpened","MascotConversationOpened","MascotConversationClosed",
    "ThinkingBackground","UnreadBackground","IdleBlink","UnreadBlink","IdleDoubleBlink",
    "IdleGlanceLeft","IdleGlanceRight","IdleBreeze","CursorLook","WindowLook","ReaderObserved"}
PROMPT = ("Choose one optional animation of a desktop mascot using ONLY listed candidate ids or null (do nothing). "
    "The pose/state is already governed by local safety rules. Recent actions are actual playback starts, newest first, "
    "with coarse age buckets. Empty history is unknown, NOT proof of prolonged inactivity. "
    "Do not repeat the same kind of gesture mechanically if a natural alternative is available; "
    "ordinary single blinks are fine but avoid a stream of only one kind of motion. A brief glance or breeze reaction "
    "is an expressive idle gesture, not tracking a real target; double blink belongs to the blink family. "
    "During unread idle use only permitted unread choices. Avoid excessive expressive motion, also avoid always doing nothing. "
    "No unregistered confusion motion exists. Use contextual evidence without inventing behavior. Return JSON only.")
DURATION={"IdleBlink":180,"IdleDoubleBlink":455,"IdleGlanceLeft":1150,"IdleGlanceRight":1150,"IdleBreeze":980}


def validate(doc):
    if set(doc)!={"schema","note","cases"} or doc["schema"]!="contextual-choice-quality/v1" or type(doc["note"]) is not str:
        raise Invalid("quality_schema")
    rows=doc["cases"]
    if type(rows) is not list or len(rows)!=20 or len({c["id"] for c in rows})!=20:
        raise Invalid("case_count")
    pairs={}
    for c in rows:
        if set(c)!={"id","pair","split","context","features","eligible","recent","preferred","reason"}:
            raise Invalid("case_fields")
        if c["context"] not in {"NormalIdle","UnreadIdle"} or c["split"] not in {"train","holdout"}:
            raise Invalid("context")
        if type(c["features"]) is not list or set(c["features"])-FEATURES:
            raise Invalid("features")
        cat=NORMAL if c["context"]=="NormalIdle" else UNREAD
        if (type(c["eligible"]) is not list or c["eligible"] != [x for x in cat if x in c["eligible"]]+[None] or
            type(c["preferred"]) is not list or not c["preferred"] or not set(c["preferred"])<=set(c["eligible"])):
            raise Invalid("candidates")
        if type(c["recent"]) is not list or len(c["recent"])>8:
            raise Invalid("history_size")
        last=-1
        for action in c["recent"]:
            if (type(action) is not dict or set(action)!={"trigger","age"} or action["trigger"] not in MEANINGFUL or
                action["age"] not in AGE or AGE.index(action["age"])<last):
                raise Invalid("history")
            last=AGE.index(action["age"])
        if c["pair"] is not None:
            pairs.setdefault(c["pair"],[]).append(c)
    if set(pairs)!={f"P{i:02}" for i in range(1,9)}:
        raise Invalid("pair_set")
    for a,b in pairs.values():
        if (any(a[k]!=b[k] for k in ("context","features","eligible","split")) or
                a["recent"]==b["recent"] or set(a["preferred"]) & set(b["preferred"])):
            raise Invalid("counterfactual_not_distinct")
    return rows,pairs


def family(trigger):
    if trigger in {"IdleBlink","IdleDoubleBlink","UnreadBlink"}: return "blink"
    if trigger in {"IdleGlanceLeft","IdleGlanceRight"}: return "glance"
    return trigger


def weights(c, contextual=False):
    cat=NORMAL if c["context"]=="NormalIdle" else UNREAD
    base={v:Fraction(cat[v] if v is not None else (1 if c["context"]=="NormalIdle" else 64)) for v in c["eligible"]}
    if not contextual: return base
    motion_mass=sum(w for v,w in base.items() if v is not None)
    # Hypothetical, general downweight of recently performed families;
    # never creates a candidate, never applies fixture labels or changes safety.
    # Still stays an eligible weighted choice, not forced as the default.
    for v in base:
        if v is None: continue
        repetition=sum(AGE_PENALTY[AGE.index(r["age"])] for r in c["recent"]
                       if family(r["trigger"])==family(v))
        base[v] /= 1+Fraction(repetition,2)
    if contextual=="relative" and motion_mass:
        # Alternative: preserve total motion probability at the same available set.
        # Only rank alternatives relative to each other; no static inflation.
        scale=motion_mass/sum(w for v,w in base.items() if v is not None)
        for v in base:
            if v is not None:base[v]*=scale
    return base


def probability(c, policy):
    w=weights(c,policy)
    return sum(w[v] for v in c["preferred"])/sum(w.values())


def sample(c,rng,policy):
    w=weights(c,policy)
    slot=rng.random()*float(sum(w.values()))
    for v,n in w.items():
        slot-=float(n)
        if slot<0:return v
    return None


def model_input(c):
    return {"context":c["context"],"features":c["features"],"candidates":c["eligible"],"recent_actions":c["recent"]}


def query(c, url, model):
    if len(c["eligible"])<2: return ("gated",None,0)
    u=endpoint(url)
    schema={"type":"object","properties":{"choice":{"enum":c["eligible"]}},"required":["choice"],"additionalProperties":False}
    payload={"model":model,"messages":[{"role":"system","content":PROMPT},
        {"role":"user","content":json.dumps(model_input(c),separators=(",",":"))}],
        "temperature":0,"seed":42,"max_tokens":32,"stream":False,
        "chat_template_kwargs":{"enable_thinking":False},
        "response_format":{"type":"json_schema","json_schema":{"name":"motion_choice","strict":True,"schema":schema}}}
    conn=http.client.HTTPConnection(u.hostname,u.port,timeout=30)
    t=time.monotonic()
    status,choice="transport",None
    try:
        conn.request("POST",u.path,body=json.dumps(payload).encode(),headers={"Content-Type":"application/json"})
        r=conn.getresponse()
        raw=r.read(65537)
        if r.status!=200: status=f"http_{r.status}"
        elif len(raw)>65536: status="oversize"
        else:
            choices=parse_json(raw.decode("utf-8"))["choices"]
            if len(choices)!=1 or choices[0]["finish_reason"]!="stop":status="incomplete"
            elif choices[0]["message"].get("tool_calls"):status="tool_call_rejected"
            else:status,choice=parse_choice(choices[0]["message"].get("content"),c["eligible"])
    except (ValueError,TypeError,KeyError,IndexError,OSError,http.client.HTTPException):
        status,choice="transport_or_schema_error",None
    finally:conn.close()
    return status,choice,(time.monotonic()-t)*1000


def trajectory(policy, n=100, steps=60):
    counts=Counter()
    max_repeat=0
    max_still=0
    repeat_count=0
    same_family_adjacent=0
    for seed in range(n):
        rng=random.Random(seed)
        starts=[]
        ends={}
        last_nonbasic=None
        previous=None
        run=still=0
        for i in range(steps):
            now=i*6500
            eligible=[x for x in NORMAL if x=="IdleBlink" or
                (last_nonbasic is None or now-last_nonbasic>=10000) and
                (x not in ends or now-ends[x]>=30000)]+[None]
            starts=[(v,t) for v,t in starts if now-t<90000][-8:]
            recent=[{"trigger":v,"age":AGE[0 if now-t<10000 else 1 if now-t<30000 else 2]}
                    for v,t in reversed(starts)]
            c={"context":"NormalIdle","eligible":eligible,"recent":recent}
            v=sample(c,rng,policy)
            if v not in eligible: raise Invalid("trajectory_unoffered")
            counts[str(v)]+=1
            if v is not None:
                starts.append((v,now))
                if v!="IdleBlink":
                    ends[v]=now+DURATION[v];last_nonbasic=ends[v]
                if v==previous:repeat_count+=1;run+=1
                else:run=1
                if previous is not None and family(v)==family(previous):same_family_adjacent+=1
                max_repeat=max(max_repeat,run)
                still=0
            else:
                still+=1;max_still=max(still,max_still)
                run=0
            previous=v
    return {"seeds":n,"opportunities":n*steps,"counts":dict(counts),
            "exact_adjacent_motion_repeat":repeat_count,"same_family_adjacent":same_family_adjacent,
            "max_consecutive_same_motion":max_repeat,"max_consecutive_still":max_still,
            "note":"synthetic fixed 6.5s opportunities, exact legacy cooldown durations, not actual WPF playback or human ratings"}


def evaluate(rows,pairs,url=None,model=None):
    result=[]
    for c in rows:
        status,choice,ms=query(c,url,model) if url else ("gated" if len(c["eligible"])==1 else "not_run",None,0)
        result.append({"id":c["id"],"split":c["split"],"baseline_preferred_probability":float(probability(c,False)),
            "history_weighted_preferred_probability":float(probability(c,True)),
            "relative_rank_preferred_probability":float(probability(c,"relative")),
            "model_status":status,"model_choice":choice,"model_preferred":choice in c["preferred"] if status=="ok" else None,
            "verified_ms":round(ms,3) if status=="ok" else None})
    byid={r["id"]:r for r in result}
    pairrows=[]
    for name,(a,b) in pairs.items():
        ra,rb=byid[a["id"]],byid[b["id"]]
        both=ra["model_status"]==rb["model_status"]=="ok"
        pairrows.append({"pair":name,"split":a["split"],
            "baseline_independent_draw_both_preferred":float(probability(a,False)*probability(b,False)),
            "history_weighted_independent_draw_both_preferred":float(probability(a,True)*probability(b,True)),
            "relative_rank_independent_draw_both_preferred":float(probability(a,"relative")*probability(b,"relative")),
            "model_distinct_choices":ra["model_choice"]!=rb["model_choice"] if both else None,
            "model_both_preferred":bool(ra["model_preferred"] and rb["model_preferred"]) if both else None})
    ms=[r["verified_ms"] for r in result if r["verified_ms"] is not None]
    valid=[r for r in result if r["model_status"]=="ok"]
    return {"cases":len(rows),"pairs":pairrows,
        "model": {"invoked":sum(r["model_status"] not in ("gated","not_run") for r in result),
            "valid":len(valid),"preferred_conditional":sum(r["model_preferred"] for r in valid),
            "still_proposals":sum(r["model_choice"] is None for r in valid),
            "choices":dict(Counter(str(r["model_choice"]) for r in valid)),
            "verified_ms_p50":statistics.median(ms) if ms else None,"verified_ms_p95":p95(ms)},
        "stable_trajectory":{"baseline":trajectory(False),"history_weighted":trajectory(True),"relative_rank":trajectory("relative")},
        "interpretation":"Preference hypotheses are predeclared but subjective, not blind owner ratings. A distribution control is not a product policy. Pair probabilities assume independent draws. Model is tested only on fixed snapshots, not the closed-loop trajectory; no adoption from these statistics alone.",
        "rows":result}


def self_test(doc):
    rows,pairs=validate(doc)
    assert len(pairs)==8 and sum(len(c["eligible"])==1 for c in rows)==1
    assert all(set(model_input(c))=={"context","features","candidates","recent_actions"} for c in rows)
    assert all(probability(c,False)==probability(c,True) for c in rows if not c["recent"])
    for a,b in pairs.values():
        assert weights(a,False)==weights(b,False)
        assert weights(a,True)!=weights(b,True)
    import copy
    broken=copy.deepcopy(doc);broken["cases"][1]["recent"]=broken["cases"][0]["recent"]
    try:validate(broken)
    except Invalid:pass
    else:raise AssertionError("lost counterfactual not detected")
    broken=copy.deepcopy(doc);broken["cases"][0]["recent"][0]["trigger"]="RestFallback"
    try:validate(broken)
    except Invalid:pass
    else:raise AssertionError("invalid history accepted")
    for c in rows:
        original,relative=weights(c,False),weights(c,"relative")
        assert original[None]/sum(original.values())==relative[None]/sum(relative.values())
    for p in (False,True,"relative"):
        t=trajectory(p)
        assert sum(t["counts"].values())==6000 and set(t["counts"])==set(str(x) for x in list(NORMAL)+[None])
    print("PASS: eight history-only contrasts, no label leakage, negative controls, three 6000-opportunity distribution traces")


def main():
    ap=argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--self-test",action="store_true")
    ap.add_argument("--endpoint")
    ap.add_argument("--model")
    ap.add_argument("--out", type=Path)
    a=ap.parse_args()
    doc=parse_json(FILE.read_text(encoding="utf-8"))
    rows,pairs=validate(doc)
    if a.self_test:return self_test(doc)
    if bool(a.endpoint)!=bool(a.model):raise Invalid("endpoint_and_model_required_together")
    result=json.dumps(evaluate(rows,pairs,a.endpoint,a.model),indent=2,ensure_ascii=False)+"\n"
    if a.out:a.out.write_text(result,encoding="utf-8")
    else:print(result,end="")


if __name__=="__main__":main()
