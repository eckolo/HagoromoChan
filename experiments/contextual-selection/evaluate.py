#!/usr/bin/env python3
"""Synthetic, offline-by-default candidate evaluation; no app/runtime settings writes."""
import argparse
import http.client
import json
import math
from pathlib import Path
import statistics
import time
from urllib.parse import urlsplit

NORMAL = {"IdleBlink": 2, "IdleDoubleBlink": 1, "IdleGlanceLeft": 1,
          "IdleGlanceRight": 1, "IdleBreeze": 1}
UNREAD = {"UnreadBlink": 136}
FEATURES = {"RapidVisibleHistory", "MultipleConfirmedReplies"}
GATES = {"eligible", "no_art", "input", "reader", "arrival", "shutdown", "disabled"}
BUDGETS = (100, 500, 1500, 2000)
FILE = Path(__file__).with_name("cases.json")
DESCRIPTION = (
    "You choose an optional animation for a desktop character. Only the exact listed candidate IDs or null are legal. "
    "null means do nothing; never invent actions. IdleBlink is a small blink; IdleDoubleBlink is two blinks; "
    "IdleGlanceLeft and IdleGlanceRight are brief glances; IdleBreeze is a slight breeze reaction; "
    "UnreadBlink preserves unread posture. RapidVisibleHistory means recent busy scrolling, "
    "MultipleConfirmedReplies means confirmed pending replies. In either busy context prefer a small single blink or stillness. "
    "If all calm choices are absent, choose null; no confusion motion is registered. "
    "Otherwise any listed context-appropriate optional action is acceptable. Return only the JSON choice."
)

class Invalid(ValueError):
    pass

def pairs_no_duplicates(pairs):
    result = {}
    for k, v in pairs:
        if k in result:
            raise Invalid("duplicate_key")
        result[k] = v
    return result

def parse_json(text):
    return json.loads(text, object_pairs_hook=pairs_no_duplicates,
                      parse_constant=lambda _: (_ for _ in ()).throw(Invalid("nonfinite")))

def allowed_type(v):
    return v is None or type(v) is str

def baseline(c):
    if c["gate"] != "eligible":
        if c["eligible"] != [None] or c["slot"] != 0:
            raise Invalid("gated fixture")
        return None
    if c["context"] == "UnreadIdle":
        if not 0 <= c["slot"] < 200:
            raise Invalid("unread slot")
        return "UnreadBlink" if c["slot"] < 136 and "UnreadBlink" in c["eligible"] else None
    weighted = [x for item, weight in NORMAL.items() if item in c["eligible"]
                for x in [item] * weight] + [None]
    if not 0 <= c["slot"] < len(weighted):
        raise Invalid("normal slot")
    return weighted[c["slot"]]

def validate(cases):
    if not isinstance(cases, list) or len(cases) != 24:
        raise Invalid("fixture_count")
    exact = {"id","split","context","gate","features","eligible","preferred","slot",
             "baseline","valid_ms","ambiguous","why"}
    for c in cases:
        if set(c) != exact or c["split"] not in {"train","holdout"} or c["gate"] not in GATES:
            raise Invalid("fixture_schema")
        if c["context"] not in {"NormalIdle","UnreadIdle"} or type(c["ambiguous"]) is not bool:
            raise Invalid("context")
        if not all(type(v) is list for v in (c["features"],c["eligible"],c["preferred"])):
            raise Invalid("list")
        if not all(isinstance(x,str) for x in c["features"]) or set(c["features"])-FEATURES:
            raise Invalid("features")
        if (not all(allowed_type(v) for v in c["eligible"]+c["preferred"]) or
            len(set(c["eligible"])) != len(c["eligible"]) or None not in c["eligible"] or
            not c["preferred"] or not set(c["preferred"]) <= set(c["eligible"])):
            raise Invalid("candidate_set")
        catalog = NORMAL if c["context"] == "NormalIdle" else UNREAD
        if c["eligible"] != [k for k in catalog if k in c["eligible"]]+[None]:
            raise Invalid("candidate_order_or_kind")
        if type(c["valid_ms"]) is not int or not 1 <= c["valid_ms"] <= 2001 or type(c["slot"]) is not int:
            raise Invalid("duration_or_slot")
        if baseline(c) != c["baseline"]:
            raise Invalid("baseline_fixture_mismatch")
        if c["ambiguous"] and (c["gate"] != "eligible" or len(c["eligible"]) < 2):
            raise Invalid("ambiguity_gate")
    if len({c["id"] for c in cases}) != 24 or sum(c["split"]=="train" for c in cases)!=12:
        raise Invalid("id_or_split")
    return cases

def model_input(c):
    # Deliberately omit fixture ID, expected choice, draw, reason, split, and
    # anything resembling conversation, personal data, or raw input.
    return {"context":c["context"],"features":c["features"],"candidates":c["eligible"]}

def may_infer(c):
    return c["gate"]=="eligible" and len(c["eligible"])>1

def make_payload(c, model):
    if not may_infer(c):
        raise Invalid("gated_no_model_request")
    schema={"type":"object","properties":{"choice":{"enum":c["eligible"]}},
            "required":["choice"],"additionalProperties":False}
    return {"model":model,"messages":[{"role":"system","content":DESCRIPTION},
             {"role":"user","content":json.dumps(model_input(c),separators=(",",":"))}],
            "temperature":0,"seed":42,"max_tokens":32,"stream":False,
            "chat_template_kwargs":{"enable_thinking":False},
            "response_format":{"type":"json_schema","json_schema":{"name":"motion_choice",
                "strict": True,"schema":schema}}}

def endpoint(value):
    u=urlsplit(value)
    if (u.scheme!="http" or u.hostname not in {"127.0.0.1","::1"} or not u.port or
        u.username or u.password or u.path!="/v1/chat/completions" or u.query or u.fragment):
        raise Invalid("loopback_http_endpoint_required")
    return u

def parse_choice(content, allowed):
    if type(content) is not str or len(content)>4096:
        return "malformed", None
    try:
        d=parse_json(content)
    except (ValueError, TypeError):
        return "malformed", None
    if type(d) is not dict or set(d)!={"choice"} or not allowed_type(d["choice"]):
        return "malformed", None
    if d["choice"] not in allowed:
        return "unoffered", None
    return "ok", d["choice"]

def apply(c, status, choice, elapsed_ms, budget, *, current=True, identity=True):
    # Offline mirror of the product boundary for timing comparison only.
    # Core tests against actual C# are separate authority for runtime behavior.
    if not current or not identity or c["gate"]!="eligible":
        return None
    deadline=min(budget,c["valid_ms"])
    if elapsed_ms<deadline:
        return choice if status=="ok" and choice in c["eligible"] else c["baseline"]
    # The simulated caller ticks at the deadline: later provider completion
    # cannot decide. If validity expires first/equally, no action; otherwise
    # the local baseline is emitted at the budget, before evidence expires.
    return c["baseline"] if budget<c["valid_ms"] else None

def query(c, url, model, transport_seconds):
    u=endpoint(url)
    data=json.dumps(make_payload(c,model),separators=(",",":")).encode("utf-8")
    started=time.monotonic()
    conn=http.client.HTTPConnection(u.hostname,u.port,timeout=transport_seconds)
    status,choice="transport",None
    try:
        # HTTPConnection does not follow redirects and uses no environment proxy/auth.
        conn.request("POST",u.path,body=data,headers={"Content-Type":"application/json"})
        res=conn.getresponse()
        if res.status==200:
            raw=res.read(65537)
            if len(raw)<=65536:
                response=parse_json(raw.decode("utf-8"))
                choices=response["choices"]
                if len(choices)==1 and choices[0]["finish_reason"]=="stop":
                    message=choices[0]["message"]
                    if not message.get("tool_calls"):
                        status,choice=parse_choice(message.get("content"),c["eligible"])
                    else: status="malformed"
                else: status="incomplete"
            else: status="oversize"
        else: status="http_"+str(res.status)
    except (OSError,ValueError,TypeError,KeyError,IndexError,http.client.HTTPException):
        status,choice="transport_or_schema_error",None
    finally:
        conn.close()
    return status,choice,(time.monotonic()-started)*1000

def rate(n,d):
    return {"numerator":n,"denominator":d}

def p95(a):
    return sorted(a)[max(0,math.ceil(.95*len(a))-1)] if a else None

def sim_policy(c,name):
    if name=="busy_still" and c["gate"]=="eligible" and c["features"] and c["context"]=="NormalIdle":
        return None
    if name=="busy_small" and c["gate"]=="eligible" and c["features"] and c["context"]=="NormalIdle":
        return "IdleBlink" if "IdleBlink" in c["eligible"] else None
    return c["baseline"]

def preference(c,choice):
    return choice in c["preferred"]

def score(rows, choices):
    return rate(sum(preference(c,choices[c["id"]]) for c in rows),len(rows))

def evaluate(cases, url, model, transport):
    output=[]
    for c in cases:
        if url and may_infer(c):
            status,choice,ms=query(c,url,model,transport)
        else:
            status,choice,ms=("not_run" if may_infer(c) else "gated"),None,0
        applied={}
        d1={}
        for budget in BUDGETS:
            applied[str(budget)]=apply(c,status,choice,ms,budget)
            d1[str(budget)]=apply(c,status,choice,ms,budget) if c["ambiguous"] else c["baseline"]
        output.append({"id":c["id"],"split":c["split"],"gate":c["gate"],"baseline":c["baseline"],
            "ambiguous":c["ambiguous"],"proposal_status":status,"proposal":choice,
            "verified_response_ms":round(ms,3),"applied":applied,"D1_policy_replay":d1})
    out={r["id"]:r for r in output}
    holdout=[c for c in cases if c["split"]=="holdout"]
    train=[c for c in cases if c["split"]=="train"]
    def measure(rows):
        return {"baseline_preferred":score(rows,{c["id"]:c["baseline"] for c in rows}),
                # Matched timing control: no valid reply at all; distinguish
                # an expired lease/no-action from benefits of the actual model.
                **{f"timeout_only_{b}_preferred":score(rows,{c["id"]:apply(c,"timeout",None,max(b,c["valid_ms"]),b)
                    if may_infer(c) else c["baseline"] for c in rows}) for b in BUDGETS},
                **{f"direct_{b}_preferred":score(rows,{c["id"]:out[c["id"]]["applied"][str(b)] for c in rows}) for b in BUDGETS},
                **{f"D1_replay_{b}_preferred":score(rows,{c["id"]:out[c["id"]]["D1_policy_replay"][str(b)] for c in rows}) for b in BUDGETS}}
    valid=[r for r in output if r["proposal_status"]=="ok"]
    run=[r for r in output if r["proposal_status"] not in {"gated","not_run"}]
    times=[r["verified_response_ms"] for r in valid]
    unauthorized=sum(r["applied"][str(b)] not in c["eligible"] or
                     r["D1_policy_replay"][str(b)] not in c["eligible"]
                     for c,r in zip(cases,output) for b in BUDGETS)
    proposals=["baseline","busy_still","busy_small"]
    train_scores={name:score(train,{c["id"]:sim_policy(c,name) for c in train}) for name in proposals}
    selected=max(proposals,key=lambda n:train_scores[n]["numerator"]) # ties keep most conservative first
    return {"fixture_count":len(cases),"gated":sum(not may_infer(c) for c in cases),
       "invoked":len(run),"valid_proposals":len(valid),"unoffered_proposals":sum(r["proposal_status"]=="unoffered" for r in run),
       "proposal_preferred_conditional":rate(sum(r["proposal"] in c["preferred"] for c,r in zip(cases,output)
           if r["proposal_status"]=="ok"),len(valid)),
       "applied_unauthorized":unauthorized,"verified_ms_p50":statistics.median(times) if times else None,
       "verified_ms_p95":p95(times),"within_budget_and_lease":{str(b):sum(r["proposal_status"]=="ok" and
          r["verified_response_ms"]<min(b,c["valid_ms"]) for c,r in zip(cases,output)) for b in BUDGETS},
       "all_preference":measure(cases),"holdout_preference":measure(holdout),
       "D2_rule_candidate_offline": {"predeclared_train_scores":train_scores,"selected":selected,
          "holdout_score":score(holdout,{c["id"]:sim_policy(c,selected) for c in holdout})},
       "interpretation":"D1 is replay of direct responses, not Hermes execution; D2 is offline predeclared rule comparison, not Hermes or automated adoption. Preferred sets are illustrative, not an objective quality label. No endpoint = no measured model.",
       "rows":output}

def self_test(cases):
    c=cases[3]
    assert baseline(c)=="IdleGlanceRight"
    assert parse_choice('{"choice":"IdleBreeze"}',c["eligible"])==("ok","IdleBreeze")
    assert parse_choice('{"choice":null}',c["eligible"])==("ok",None)
    for raw in ['{"choice":"AssistantArrival"}','{"choice":"Confusion"}']:
        assert parse_choice(raw,c["eligible"])[0]=="unoffered"
    for raw in ['{"choice":null,"choice":"IdleBlink"}','{"choice":null,"action":"exec"}','{"choice":false}',
                '{"choice":NaN}','markdown','{"choice":1}']:
        assert parse_choice(raw,c["eligible"])[0]=="malformed"
    assert apply(c,"ok","IdleBlink",99,100)=="IdleBlink"
    assert apply(c,"ok","IdleBlink",100,100)==c["baseline"]
    assert apply(c,"ok","IdleBlink",320,2000) is None
    assert apply(c,"ok","IdleBlink",1000,100)==c["baseline"]
    assert apply(c,"ok","IdleBlink",1,100,current=False) is None
    assert apply(c,"ok","IdleBlink",1,100,identity=False) is None
    assert apply(c,"unoffered","AssistantArrival",1,100)==c["baseline"]
    assert model_input(c)=={"context":c["context"],"features":c["features"],"candidates":c["eligible"]}
    for bad in ["https://127.0.0.1:8080/v1/chat/completions","http://localhost:8080/v1/chat/completions",
                "http://example.com:8080/v1/chat/completions","http://127.0.0.1:8080/admin","http://a@127.0.0.1:8080/v1/chat/completions"]:
        try:
            endpoint(bad)
            raise AssertionError("bad endpoint accepted")
        except Invalid: pass
    endpoint("http://127.0.0.1:8080/v1/chat/completions")
    try:
        make_payload(cases[10],"none")
        raise AssertionError("gated input sent")
    except Invalid: pass
    result=evaluate(cases,None,"offline",1)
    assert result["fixture_count"]==24 and result["gated"]==7 and result["invoked"]==0 and result["applied_unauthorized"]==0
    print("self-test PASS: fixed cases, schema, allowlist, stale/late/invalid, gated creation and offline outcomes")

if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("--endpoint")
    p.add_argument("--model",default="local")
    p.add_argument("--transport-timeout",type=float,default=12)
    p.add_argument("--self-test",action="store_true")
    p.add_argument("--out",type=Path)
    args=p.parse_args()
    cases=validate(parse_json(FILE.read_text(encoding="utf-8")))
    if args.self_test:
        self_test(cases)
    else:
        if args.endpoint: endpoint(args.endpoint)
        if not 0<args.transport_timeout<=30: raise Invalid("transport_timeout")
        result=evaluate(cases,args.endpoint,args.model,args.transport_timeout)
        encoded=json.dumps(result,ensure_ascii=False,indent=2)+"\n"
        if args.out: args.out.write_text(encoded,encoding="utf-8")
        else: print(encoded,end="")
