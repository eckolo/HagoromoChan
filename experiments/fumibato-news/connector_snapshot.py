"""Official Dropbox connector boundary for FumibatoNews.

This module performs NO network/file I/O, authentication or Dropbox API calls.
The Dot supplies structuredContent from the existing authorized plugin exactly
as returned by nonrecursive list, get_file_metadata, fetch, then metadata again.
No SDK, browser, download URL or mounted sync; tests use synthetic responses.
"""
from __future__ import annotations
import datetime as dt
import json
import re
import unicodedata
from typing import Any

ROOT="/久乃銑泉/HagoromoChanExchange/FumibatoNews"
EDITIONS=ROOT+"/editions"
RECEIPTS=ROOT+"/receipts"
TEST=ROOT+"/pilot-20261230"
MAX_BYTES=64*1024
MAX_PAGES=8
MAX_PAGE_ENTRIES=600
FILE_ID=re.compile(r"id:[A-Za-z0-9_-]{1,250}\Z")
NAME_EDITION=re.compile(r"news-(\d{4}-\d{2}-\d{2})-r(\d{2})\.json\Z")
NAME_PILOT_EDITION=re.compile(r"news-(\d{4}-\d{2}-\d{2})-r(\d{2})\.json\Z")
NAME_RECEIPT=re.compile(r"news-(\d{4}-\d{2}-\d{2})-r(\d{2})-(?:decision|(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})-(?:claim|sent))\.json\Z")
NS_PATH=re.compile(r"ns:[0-9]+//.+\Z")
JST=dt.timezone(dt.timedelta(hours=9))

class BoundaryError(ValueError):
    def __init__(self,code):
        self.code=code
        super().__init__(code)

def require(ok,code):
    if not ok:raise BoundaryError(code)

def text(v,limit=1024):
    return type(v) is str and 0<len(v)<=limit and unicodedata.is_normalized("NFC",v) and not any(ord(c)<32 or ord(c)==127 for c in v)

def name_date(name,regex):
    if type(name) is not str:return None
    m=regex.fullmatch(name)
    if not m:return None
    try:
        d=dt.date.fromisoformat(m[1]); rev=int(m[2])
        if m[1]!=d.isoformat() or rev<1:return None
        return d,rev
    except ValueError:return None

def utc_time(value):
    if not text(value,64):raise BoundaryError("timestamp_invalid")
    try:t=dt.datetime.fromisoformat(value.replace("Z","+00:00"))
    except ValueError:raise BoundaryError("timestamp_invalid") from None
    require(t.tzinfo is not None and t.utcoffset() is not None,"timestamp_invalid")
    return t.astimezone(dt.timezone.utc)

def is_file_id(v):
    return type(v) is str and FILE_ID.fullmatch(v) is not None

def allowed_name(path,folder,regex):
    require(text(path,512) and path.startswith(folder+"/"),"path_outside_scope")
    n=path[len(folder)+1:]
    require("/" not in n and name_date(n,regex) is not None,"path_outside_scope")
    return n

def metadata_snapshot(payload,folder,regex):
    require(type(payload) is dict and payload.get("metadata_type")=="file","not_file")
    f=payload.get("file")
    require(type(f) is dict and f.get("tag","file")=="file","not_file")
    path=f.get("path_display"); n=allowed_name(path,folder,regex)
    require(f.get("name")==n,"filename_mismatch")
    require(is_file_id(f.get("id")),"file_id_invalid")
    require(text(f.get("rev"),256),"revision_invalid")
    require(type(f.get("size")) is int and 0<f["size"]<=MAX_BYTES,"size_invalid")
    require(f.get("is_downloadable",True) is True,"not_downloadable")
    require(f.get("permissions",{}).get("can_read",True) is not False if isinstance(f.get("permissions",{}),dict) else True,"permission_denied")
    modified=utc_time(f.get("server_modified"))
    return {"path":path,"file_id":f["id"],"rev":f["rev"],
            "server_modified":modified.isoformat(timespec="microseconds").replace("+00:00","Z"),
            "size":f["size"]}

def capture_snapshot(before,fetch,after,*,folder=EDITIONS,regex=NAME_EDITION):
    """Bind extracted JSON text to unchanged official metadata; not a raw blob proof."""
    b=metadata_snapshot(before,folder,regex);a=metadata_snapshot(after,folder,regex)
    require(b==a,"metadata_changed")
    require(type(fetch) is dict and fetch.get("id")==b["file_id"],"fetch_identity_mismatch")
    require(type(fetch.get("text")) is str,"fetch_text_missing")
    meta=fetch.get("metadata")
    require(meta is None or type(meta) is dict,"fetch_metadata_invalid")
    if meta:
        if "path_display" in meta:require(meta["path_display"]==b["path"],"fetch_path_mismatch")
        if "server_modified" in meta:require(utc_time(meta["server_modified"])==utc_time(b["server_modified"]),"fetch_time_mismatch")
        if "rev" in meta:require(meta["rev"]==b["rev"],"fetch_rev_mismatch")
    try:raw=fetch["text"].encode("utf-8",errors="strict")
    except UnicodeError:raise BoundaryError("invalid_utf8") from None
    # A normalized, shortened or wrapped extraction cannot be trusted as the full JSON.
    # Matching size is not proof of original bytes: receipts use canonical parsed-text digest.
    require(len(raw)==b["size"] and len(raw)<=MAX_BYTES,"extracted_size_mismatch")
    def clean(meta):
        return {key:meta[key] for key in ("path","file_id","rev","server_modified")}
    return {"raw":raw,"metadata":clean(b),"metadata_after":clean(a)}

def scan_pages(pages,folder,run_date,lookback_days=7):
    """Validate one complete snapshot of direct children; never reuse an old cursor as fresh read."""
    require(folder in (EDITIONS,RECEIPTS),"path_outside_scope")
    require(type(run_date) is dt.date and type(lookback_days) is int and 1<=lookback_days<=7,"date_invalid")
    require(type(pages) is list and 1<=len(pages)<=MAX_PAGES,"listing_incomplete")
    regex=NAME_EDITION if folder==EDITIONS else NAME_RECEIPT
    oldest=run_date-dt.timedelta(days=lookback_days-1)
    found={}
    cursors=set()
    ids=set()
    for i,page in enumerate(pages):
        require(type(page) is dict and type(page.get("has_more")) is bool,"listing_invalid")
        has_more=page["has_more"];cursor=page.get("cursor","")
        require(type(cursor) is str,"cursor_invalid")
        require(has_more==(i<len(pages)-1),"listing_incomplete")
        if has_more:
            require(bool(cursor) and cursor not in cursors,"cursor_invalid")
            cursors.add(cursor)
        else:
            require(cursor=="","listing_incomplete")
        entries=page.get("entries")
        if entries is None:entries=[]
        require(type(entries) is list and len(entries)<=MAX_PAGE_ENTRIES,"listing_invalid")
        for e in entries:
            require(type(e) is dict,"listing_invalid")
            # Unknown files/folders are not opened. A plausible matching name must be exact
            # folder, date and file identity, otherwise stop this snapshot (no false absence).
            n=e.get("name")
            parsed=name_date(n,regex)
            if not parsed:
                if type(n) is str and name_date(n.casefold(),regex) is not None:
                    raise BoundaryError("noncanonical_name")
                continue
            d,rev=parsed
            if not oldest<=d<=run_date:continue
            require(e.get("object_type")=="file","candidate_not_file")
            require(e.get("path_display")==folder+"/"+n,"path_outside_scope")
            require(is_file_id(e.get("file_id")) and text(e.get("path"),1024) and NS_PATH.fullmatch(e["path"]) is not None,"identity_invalid")
            require(n not in found and e["file_id"] not in ids,"listing_conflict")
            ids.add(e["file_id"])
            found[n]={"path":e["path"],"path_display":e["path_display"],"file_id":e["file_id"],
                      "edition_date":d.isoformat(),"revision":rev}
    return dict(sorted(found.items()))

def schedule_state(now,edition_found):
    """Only same-day finite retry schedule. Missing is not publisher no_news."""
    require(type(now) is dt.datetime and now.tzinfo is not None and type(edition_found) is bool,"schedule_invalid")
    jp=now.astimezone(JST);day=jp.date();minute=jp.hour*60+jp.minute
    if edition_found:
        return {"status":"available" if 8*60<=minute<8*60+30 else "available_outside_window","edition_date":day.isoformat()}
    # Intake 08:00; if absent then fresh scan at 08:10 and 08:25.
    # Late runs never backfill automatically. Receipt IDs are independent of scheduling.
    for next_minute in (8*60,8*60+10,8*60+25):
        if minute<next_minute:
            next_time=dt.datetime.combine(day,dt.time(next_minute//60,next_minute%60),JST)
            return {"status":"awaiting_delivery","edition_date":day.isoformat(),"next_observation":next_time.isoformat()}
    if minute<8*60+30:
        return {"status":"missing_at_cutoff","edition_date":day.isoformat()}
    return {"status":"outside_intake_window","edition_date":day.isoformat()}

def collect_pages(list_folder,folder,run_date,lookback_days=7):
    """Reference orchestration via injected official-tool wrapper (no network provided).
    Tool function accepts the documented exact keyword arguments, returns structuredContent.
    On any error the caller has no completeness/absence assertion.
    """
    require(folder in (EDITIONS,RECEIPTS),"path_outside_scope")
    pages=[];cursor=None
    try:
        for _ in range(MAX_PAGES):
            page=list_folder(path=folder,recursive=False,max_results=MAX_PAGE_ENTRIES) if cursor is None else list_folder(cursor=cursor)
            require(type(page) is dict and type(page.get("has_more")) is bool,"listing_invalid")
            pages.append(page)
            if not page["has_more"]:
                return scan_pages(pages,folder,run_date,lookback_days)
            nxt=page.get("cursor")
            require(type(nxt) is str and bool(nxt) and nxt!=cursor,"cursor_invalid")
            cursor=nxt
    except BoundaryError:
        raise
    except Exception:
        raise BoundaryError("connector_unavailable") from None
    raise BoundaryError("listing_incomplete")

def read_candidate(get_file_metadata,fetch,candidate,folder=EDITIONS,regex=NAME_EDITION):
    """Use only exact file ID from validated listing and official metadata/text tools."""
    require(type(candidate) is dict and is_file_id(candidate.get("file_id")),"identity_invalid")
    fid=candidate["file_id"];path=candidate.get("path_display")
    allowed_name(path,folder,regex)
    try:
        before=get_file_metadata(path_or_file_id=fid)
        b=metadata_snapshot(before,folder,regex)
        require(b["file_id"]==fid and b["path"]==path,"listing_changed")
        response=fetch(id=fid)
        after=get_file_metadata(path_or_file_id=fid)
        return capture_snapshot(before,response,after,folder=folder,regex=regex)
    except BoundaryError:raise
    except Exception:raise BoundaryError("connector_unavailable") from None

def receipt_path(name):
    require(name_date(name,NAME_RECEIPT) is not None,"receipt_name_invalid")
    return RECEIPTS+"/"+name

def _unique_pairs(pairs):
    out={}
    for k,v in pairs:
        if k in out:raise BoundaryError("duplicate_json_key")
        out[k]=v
    return out

def canonical_json(raw):
    require(type(raw) is bytes and len(raw)<=MAX_BYTES,"size_invalid")
    try:
        val=json.loads(raw.decode("utf-8","strict"),object_pairs_hook=_unique_pairs,
                       parse_constant=lambda x:(_ for _ in ()).throw(BoundaryError("invalid_json")))
        require(type(val) is dict,"invalid_json")
        return json.dumps(val,sort_keys=True,separators=(",",":"),ensure_ascii=False,allow_nan=False).encode("utf-8")
    except BoundaryError:raise
    except (ValueError,TypeError,UnicodeError,RecursionError):raise BoundaryError("invalid_json") from None

def fresh_receipt_fence(expected_path,expected_raw,upload_result,readback,*,current_attempt):
    """Strict one-time ownership proof for writing an immutable receipt.

    current_attempt is an internal caller flag, set ONLY when the same live
    invocation called the official create-only upload and received completed
    for that operation (or its own official operation_id status).
    ALREADY_EXISTS, unknown, server timeout, restart, writer ambiguity, polling
    another invocation, incomplete readback or content mismatch -> observe only.
    This is not a proof that Dropbox identity is a separate publisher/consumer.
    """
    try:
        allowed_name(expected_path,RECEIPTS,NAME_RECEIPT)
        require(current_attempt is True,"not_current_attempt")
        require(type(upload_result) is dict and upload_result.get("status")=="completed","upload_unknown")
        f=upload_result.get("file")
        require(type(f) is dict and f.get("object_type")=="file","upload_unknown")
        fid=f.get("file_id")
        require(is_file_id(fid) and f.get("path_display")==expected_path,"upload_identity_mismatch")
        require(type(readback) is dict,"readback_missing")
        snap=capture_snapshot(readback["before"],readback["fetch"],readback["after"],
                              folder=RECEIPTS,regex=NAME_RECEIPT)
        m=snap["metadata"]
        require(m["file_id"]==fid and m["path"]==expected_path,"readback_identity_mismatch")
        if f.get("modified_time") is not None:
            require(utc_time(f["modified_time"])==utc_time(m["server_modified"]),"readback_time_mismatch")
        require(canonical_json(expected_raw)==canonical_json(snap["raw"]),"readback_content_mismatch")
        return {"state":"fresh_receipt_confirmed","file_id":fid,"rev":m["rev"]}
    except (BoundaryError,KeyError,TypeError,ValueError,UnicodeError,RecursionError):
        return {"state":"observe_only"}
