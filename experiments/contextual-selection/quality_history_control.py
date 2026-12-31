#!/usr/bin/env python3
"""Matched model control: remove only recent-actions field contents, preserve case labels locally."""
import argparse
import json
from pathlib import Path
from quality_compare import FILE, validate, parse_json, query

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--endpoint",required=True)
    p.add_argument("--model",required=True)
    p.add_argument("--out",type=Path,required=True)
    a=p.parse_args()
    rows,pairs=validate(parse_json(FILE.read_text(encoding="utf-8")))
    result=[]
    for c in rows:
        status,choice,ms=query(dict(c,recent=[]),a.endpoint,a.model)
        result.append({"id":c["id"],"status":status,"choice":choice,
                       "preferred":choice in c["preferred"] if status=="ok" else None,
                       "verified_ms":round(ms,3) if status=="ok" else None})
    byid={r["id"]:r for r in result}
    pair_results=[]
    for name,(first,second) in pairs.items():
        x,y=byid[first["id"]],byid[second["id"]]
        valid=x["status"]==y["status"]=="ok"
        pair_results.append({"pair":name,"split":first["split"],
            "distinct":x["choice"]!=y["choice"] if valid else None,
            "both_preferred":bool(x["preferred"] and y["preferred"]) if valid else None})
    a.out.write_text(json.dumps({"model":a.model,"condition":"history_empty_only","pairs":pair_results,"rows":result},indent=2)+"\n",encoding="utf-8")

if __name__=="__main__":main()
