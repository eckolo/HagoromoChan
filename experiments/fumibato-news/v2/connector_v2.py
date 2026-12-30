"""Pure validation of official Dropbox connector structuredContent for posts.
No direct Dropbox API, network, auth, or mutation. The calling Dot supplies
unmodified, successful results of authorized official plugin calls.
"""
import datetime as dt
import re
import json
ROOT="/久乃銑泉/HagoromoChanExchange/FumibatoNews/posts"
ROLES=("hagoromo","fumibato")
MAX_BYTES=128*1024
MAX_PAGES=8
MAX_ENTRIES=600
UUID=r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"
STEM=r"(?:morning|evening|extra|letter)-"+UUID+r"-r(?:0[1-9]|[1-9][0-9])"
POST=re.compile(STEM+r"\.md\Z")
RECEIPT=re.compile(STEM+r"-(?:decision|claim|ack)\.json\Z")
FID=re.compile(r"id:[A-Za-z0-9_-]{1,128}\Z")
REV=re.compile(r"[a-fA-F0-9]{8,128}\Z")
NS=re.compile(r"ns:[0-9]+//.+\Z")

class BoundaryError(ValueError):
    def __init__(self,code):self.code=code;super().__init__(code)

def require(ok,code):
    if not ok:raise BoundaryError(code)

def folder(role,box):
    require(role in ROLES and box in ("inbox","receipts"),"scope")
    return ROOT+"/"+role+"/"+box

def regex(box):
    return POST if box=="inbox" else RECEIPT

def is_id(s):return isinstance(s,str) and FID.fullmatch(s) is not None
def check_path(path,role,box):
    p=folder(role,box)+"/"
    require(isinstance(path,str) and path.startswith(p) and regex(box).fullmatch(path[len(p):]) is not None,"scope")
    return path[len(p):]

def time(s):
    require(isinstance(s,str) and len(s)<=64,"timestamp")
    try:
        t=dt.datetime.fromisoformat(s.replace("Z","+00:00"))
        require(t.utcoffset() is not None,"timestamp")
        return t.astimezone(dt.timezone.utc)
    except ValueError:raise BoundaryError("timestamp") from None

def metadata(payload,role,box):
    require(isinstance(payload,dict) and payload.get("metadata_type")=="file","not_file")
    f=payload.get("file")
    require(isinstance(f,dict) and f.get("tag","file")=="file","not_file")
    path=f.get("path_display")
    require(f.get("name")==check_path(path,role,box),"filename")
    require(is_id(f.get("id")) and isinstance(f.get("rev"),str) and REV.fullmatch(f["rev"]),"identity")
    require(type(f.get("size")) is int and 0<f["size"]<=MAX_BYTES,"size")
    require(f.get("is_downloadable",True) is True,"not_downloadable")
    require(not isinstance(f.get("permissions"),dict) or f["permissions"].get("can_read",True) is not False,"permission")
    return {"path":path,"file_id":f["id"],"rev":f["rev"],"server_modified":time(f.get("server_modified")).isoformat(timespec="microseconds").replace("+00:00","Z"),"size":f["size"]}

def capture(snapshot,role,box="inbox"):
    a=metadata(snapshot["before"],role,box);b=metadata(snapshot["after"],role,box)
    require(a==b,"metadata_changed")
    f=snapshot["fetch"]
    require(isinstance(f,dict) and f.get("id")==a["file_id"] and isinstance(f.get("text"),str),"fetch_identity")
    m=f.get("metadata")
    require(m is None or isinstance(m,dict),"fetch_metadata")
    if m:
        require("path_display" not in m or m["path_display"]==a["path"],"fetch_path")
        require("rev" not in m or m["rev"]==a["rev"],"fetch_revision")
        require("server_modified" not in m or time(m["server_modified"])==time(a["server_modified"]),"fetch_time")
    try: raw=f["text"].encode("utf-8","strict")
    except UnicodeError: raise BoundaryError("utf8") from None
    # Observed official Markdown fetch appends one trailing LF to a 329-byte
    # file, returning 330 UTF-8 bytes while metadata is unchanged. Reverse
    # only that single-byte boundary transformation for inbox Markdown.
    # This is a canonical extracted-text proof, not a raw Dropbox hash.
    # Do not trim whitespace broadly or infer any JSON receipt behavior.
    if box=="inbox" and len(raw)==a["size"]+1 and raw.endswith(b"\n") and not raw.endswith(b"\r\n"):
        raw=raw[:-1]
    require(len(raw)==a["size"],"extraction_size")
    a.pop("size")
    return raw,a,dict(a)

def scan_pages(pages,role,box="inbox"):
    root=folder(role,box);pattern=regex(box)
    require(isinstance(pages,list) and 1<=len(pages)<=MAX_PAGES,"listing_incomplete")
    found={};ids=set();cursors=set()
    for i,p in enumerate(pages):
        require(isinstance(p,dict) and type(p.get("has_more")) is bool,"listing_invalid")
        more=p["has_more"];cursor=p.get("cursor")
        require(more==(i<len(pages)-1),"listing_incomplete")
        if more:
            require(isinstance(cursor,str) and cursor and cursor not in cursors,"cursor");cursors.add(cursor)
        else:require(cursor in ("",None),"listing_incomplete")
        entries=p.get("entries")
        if entries is None:entries=[]
        require(isinstance(entries,list) and len(entries)<=MAX_ENTRIES,"listing")
        for e in entries:
            require(isinstance(e,dict),"listing")
            name=e.get("name")
            if not isinstance(name,str):continue
            if pattern.fullmatch(name) is None:
                require(pattern.fullmatch(name.casefold()) is None,"noncanonical_name");continue
            require(e.get("object_type")=="file" and e.get("path_display")==root+"/"+name,"scope")
            fid=e.get("file_id");ns=e.get("path")
            require(is_id(fid) and isinstance(ns,str) and NS.fullmatch(ns),"identity")
            require(name not in found and fid not in ids,"listing_conflict")
            ids.add(fid);found[name]={"path":ns,"path_display":e["path_display"],"file_id":fid}
    return dict(sorted(found.items()))

def read_candidate(get_meta,fetch,candidate,role,box="inbox"):
    fid=candidate["file_id"];path=candidate["path_display"]
    require(is_id(fid),"identity");check_path(path,role,box)
    try:
        before=get_meta(path_or_file_id=fid)
        m=metadata(before,role,box)
        require(m["file_id"]==fid and m["path"]==path,"changed_since_listing")
        return capture({"before":before,"fetch":fetch(id=fid),"after":get_meta(path_or_file_id=fid)},role,box)
    except BoundaryError:raise
    except Exception:raise BoundaryError("connector_unavailable") from None

def _pairs(pairs):
    d={}
    for k,v in pairs:
        require(k not in d,"duplicate_key");d[k]=v
    return d

def _canonical(raw):
    require(isinstance(raw,bytes) and len(raw)<=MAX_BYTES,"size")
    obj=json.loads(raw.decode("utf8"),object_pairs_hook=_pairs,parse_constant=lambda _:(_ for _ in ()).throw(BoundaryError("json")))
    require(isinstance(obj,dict),"json")
    return json.dumps(obj,sort_keys=True,separators=(",",":"),ensure_ascii=False,allow_nan=False)

def fresh_receipt_fence(expected_path,expected_raw,upload_result,snapshot,*,role,current_attempt):
    """Same live invocation only. Otherwise return observe_only."""
    try:
        check_path(expected_path,role,"receipts")
        require(current_attempt is True and upload_result.get("status")=="completed","ownership")
        f=upload_result["file"]
        require(f["object_type"]=="file" and f["path_display"]==expected_path,"identity")
        raw,m,_=capture(snapshot,role,"receipts")
        require(f["file_id"]==m["file_id"] and m["path"]==expected_path,"identity")
        if f.get("modified_time") is not None:require(time(f["modified_time"])==time(m["server_modified"]),"timestamp")
        require(_canonical(raw)==_canonical(expected_raw),"content")
        return {"state":"fresh_receipt_confirmed","file_id":m["file_id"],"rev":m["rev"]}
    except (BoundaryError,ValueError,KeyError,TypeError,AttributeError,UnicodeError,RecursionError):
        return {"state":"observe_only"}
