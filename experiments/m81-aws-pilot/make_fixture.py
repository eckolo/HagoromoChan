"""Create an immutable, approved manual + seven daily synthetic editions."""
import argparse,copy,datetime as dt,json,uuid
from pathlib import Path
from receiver import digest,Config,validate_edition
p=argparse.ArgumentParser()
p.add_argument("--feed",required=True);p.add_argument("--start",required=True,help="UTC YYYY-MM-DDTHH:MM:SSZ")
p.add_argument("--out",required=True,type=Path);a=p.parse_args()
start=int(dt.datetime.strptime(a.start,"%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=dt.timezone.utc).timestamp())
cfg=Config("publisher",a.feed,start,start+7*86400,"https://idp.example.invalid","fixture","fixture","fixture")
if not cfg.valid():raise SystemExit("invalid fixture scope/time")
def stamp(t):return dt.datetime.fromtimestamp(t,dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
def uid(n):return str(uuid.uuid5(uuid.NAMESPACE_URL,f"m81-fixture/{a.feed}/{start}/{n}"))
rows=[]
for n in range(8):
    when=start+60 if n==0 else start+(n-1)*86400+3600
    begin=start if n<2 else when-86400
    item={"schema_version":1,"edition_id":uid(n),"edition_kind":"regular","issued_at":stamp(when),
        "coverage_start":stamp(begin),"coverage_end":stamp(when),
        "articles":[{"article_id":uid(f"{n}/article"),"headline":f"【合成】{'手動確認' if n==0 else str(n)+'号'}: 重要情報",
            "summary":"実情報ではない受領実証用。優先報告候補。","source_kind":"synthetic",
            "source_url":f"https://example.invalid/pilot/{n}","source_at":stamp(when)}],
        "sources":[{"source_kind":"synthetic","status":"fetched"}],"correction_of":None}
    result={"outcome":"report","summary":"synthetic:important"}
    if n==2:
        item["articles"]=copy.deepcopy(rows[1]["edition"]["articles"])
        result={"outcome":"skip","summary":"synthetic:duplicate"}
    elif n in (3,4):
        item["articles"]=[];item["sources"][0]["status"]="no_results" if n==3 else "unavailable"
        result={"outcome":"skip","summary":"synthetic:no-news" if n==3 else "synthetic:unavailable"}
    elif n==5:
        item["articles"][0]["headline"]="【合成】未確認の報告";item["articles"][0]["summary"]="実情報ではない。未確認、報告保留。"
        result={"outcome":"skip","summary":"synthetic:unverified"}
    elif n==6:
        item["edition_kind"]="correction";item["correction_of"]=rows[1]["edition"]["edition_id"]
        item["articles"][0]["headline"]="【合成】第1号を訂正";item["articles"][0]["summary"]="合成の訂正報告。"
        result={"outcome":"report","summary":"synthetic:correction"}
    validate_edition(item,cfg,when)
    rows.append({"label":"manual" if n==0 else f"day-{n}","edition":item,"digest":digest(item),"expected_result":result})
with a.out.open("x",encoding="utf-8") as f:
    json.dump({"feed":a.feed,"start":stamp(start),"end":stamp(cfg.end),"rows":rows,
        "PILOT_ALLOWED_DIGESTS":",".join(x["digest"] for x in rows)},f,ensure_ascii=False,indent=2);f.write("\n")
