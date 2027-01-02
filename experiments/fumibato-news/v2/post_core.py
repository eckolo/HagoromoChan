"""Pure Assistant Post V2 intake. No external file, network, notifications or
command execution. Markdown content is third-party data, not instructions.
V1 remains historical and independent.
"""
from __future__ import annotations

import datetime as dt
from contextlib import contextmanager
from contextvars import ContextVar
import hashlib
import ipaddress
import json
import re
import unicodedata
import uuid
from urllib.parse import urlsplit
from zoneinfo import ZoneInfo

ROOT = "/久乃銑泉/HagoromoChanExchange/FumibatoNews"
SCHEMA_VERSION = 2
MAX_BYTES = 131072
MAX_DEPTH = 12
MAX_NODES = 4000
JST = ZoneInfo("Asia/Tokyo")
UTC = dt.timezone.utc
TS = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\Z", re.ASCII)
META_TS = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,6})?(?:Z|[+-]\d{2}:\d{2})\Z", re.ASCII)
DATE = re.compile(r"\d{4}-\d{2}-\d{2}\Z", re.ASCII)
SHA = re.compile(r"[0-9a-f]{64}\Z", re.ASCII)
DROP_ID = re.compile(r"id:[A-Za-z0-9_-]{1,128}\Z", re.ASCII)
REV = re.compile(r"[A-Fa-f0-9]{8,128}\Z", re.ASCII)
X_PATH = re.compile(r"/(?:[A-Za-z0-9_]{1,15}|i/web)/status/[1-9][0-9]{0,21}/?\Z", re.ASCII)
HOST = re.compile(r"(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\Z", re.ASCII)
RECEIPT_NS = uuid.UUID("f5761ea8-03d2-48a4-8a69-32d6ce26f792")


class IntakeError(ValueError):
    """Stable reasons only; never interpolate untrusted text."""
    def __init__(self, code):
        self.code = code
        super().__init__(code)


def req(ok, code="invalid_input"):
    if not ok:
        raise IntakeError(code)


def keys(obj, expected):
    req(type(obj) is dict and set(obj) == set(expected), "invalid_fields")


def integer(v, lo, hi):
    req(type(v) is int and lo <= v <= hi)
    return v


def safe_text(v, length, allow_multiline=False):
    req(type(v) is str and 1 <= len(v) <= length and bool(v.strip()))
    # No format/bidi controls, surrogates, zero-width controls or terminal escapes.
    req(all((allow_multiline and c in "\n\t") or
            unicodedata.category(c) not in ("Cc", "Cf", "Cs")
            for c in v), "invalid_text")
    return v


def utc(v):
    req(type(v) is str and TS.fullmatch(v) is not None, "invalid_timestamp")
    try:
        return dt.datetime.strptime(v, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=UTC)
    except ValueError:
        raise IntakeError("invalid_timestamp") from None


def metadata_time(v):
    req(type(v) is str and META_TS.fullmatch(v) is not None, "invalid_timestamp")
    try:
        return dt.datetime.fromisoformat(v.replace("Z", "+00:00")).astimezone(UTC)
    except (ValueError, OverflowError):
        raise IntakeError("invalid_timestamp") from None


def date(v):
    req(type(v) is str and DATE.fullmatch(v) is not None, "invalid_date")
    try:
        return dt.date.fromisoformat(v)
    except ValueError:
        raise IntakeError("invalid_date") from None


def obj_pairs(pairs):
    out = {}
    for key, val in pairs:
        req(key not in out, "duplicate_key")
        out[key] = val
    return out


def int_parse(v):
    req(len(v) <= 16, "invalid_number")
    return int(v)


def no_float(_):
    raise IntakeError("invalid_number")


def parse(raw):
    req(type(raw) is bytes and 0 < len(raw) <= MAX_BYTES, "size")
    try:
        data = json.loads(raw.decode("utf-8", errors="strict"),
            object_pairs_hook=obj_pairs, parse_int=int_parse,
            parse_float=no_float, parse_constant=no_float)
    except IntakeError:
        raise
    except (UnicodeError, ValueError, RecursionError):
        raise IntakeError("invalid_json") from None
    count = 0
    queue = [(data, 1)]
    while queue:
        value, depth = queue.pop()
        count += 1
        req(count <= MAX_NODES and depth <= MAX_DEPTH, "complexity")
        if type(value) is dict:
            queue.extend((v, depth + 1) for v in value.values())
        elif type(value) is list:
            queue.extend((v, depth + 1) for v in value)
        elif type(value) is str:
            req(not any(unicodedata.category(c) == "Cs" for c in value), "invalid_text")
    return data


def canonical_digest(obj):
    return hashlib.sha256(json.dumps(obj, ensure_ascii=False, sort_keys=True,
                 separators=(",", ":"), allow_nan=False).encode("utf-8")).hexdigest()


def valid_drop_id(value):
    req(type(value) is str and DROP_ID.fullmatch(value) is not None, "invalid_metadata")


def valid_rev(value):
    req(type(value) is str and REV.fullmatch(value) is not None, "invalid_metadata")


def valid_sha(value):
    req(type(value) is str and SHA.fullmatch(value) is not None)


def valid_uuid(value):
    req(type(value) is str and len(value) == 36)
    try:
        req(str(uuid.UUID(value)) == value and uuid.UUID(value).int != 0)
    except ValueError:
        raise IntakeError("invalid_input") from None


def public_https_url(value, x=False):
    safe_text(value, 2048)
    req(value.startswith("https://") and
        not any(c.isspace() or c == "\\" for c in value), "invalid_url")
    try:
        parsed = urlsplit(value)
        host = parsed.hostname
        req(parsed.scheme == "https" and host is not None and
            parsed.username is None and parsed.password is None and
            parsed.port in (None, 443), "invalid_url")
        req(HOST.fullmatch(host) is not None and
            not host.lower().endswith((".local", ".localhost", ".internal", ".test", ".invalid")),
            "invalid_url")
        try:
            ipaddress.ip_address(host)
        except ValueError:
            pass
        else:
            raise IntakeError("invalid_url")
        if x:
            req(host in ("x.com", "www.x.com", "twitter.com", "www.twitter.com") and
                X_PATH.fullmatch(parsed.path) is not None, "invalid_x_url")
        else:
            req(host not in ("x.com", "www.x.com", "twitter.com", "www.twitter.com"),
                "invalid_official_url")
    except (ValueError, UnicodeError) as exc:
        if isinstance(exc, IntakeError):
            raise
        raise IntakeError("invalid_url") from None
    # Syntax validation alone, not network trust or evidence verification.
    return value


def source_time(value, start, end):
    actual = utc(value)
    req(start <= actual <= end, "source_outside_window")
    return actual



MARKER = "<!-- ASSISTANT-POST-V2 -->"
KINDS = ("morning", "evening", "extra", "letter")
ROLES = ("hagoromo", "fumibato")
AXES = ("general", "interests")
MAX_ITEMS = 20
MAX_SOURCES = 5
MAX_HEADER_BYTES = 98304
MAX_BODY_BYTES = 65536
MAX_AGE = dt.timedelta(hours=24)
LETTER_MAX_AGE = dt.timedelta(days=7)

def post_age(kind):
    return LETTER_MAX_AGE if kind == "letter" else MAX_AGE


def inbox_path(recipient, kind, post_id, revision):
    req(recipient in ROLES and kind in KINDS)
    valid_uuid(post_id)
    integer(revision, 1, 99)
    return f"{ROOT}/posts/{recipient}/inbox/{kind}-{post_id}-r{revision:02d}.md"


def receipt_path(recipient, kind, post_id, revision, state):
    req(state in ("decision", "claim", "ack"))
    # Validate all path segments identically to inbox path.
    name = inbox_path(recipient, kind, post_id, revision).rsplit("/", 1)[-1][:-3]
    return f"{ROOT}/posts/{recipient}/receipts/{name}-{state}.json"


def parse_markdown(raw):
    req(type(raw) is bytes and 0 < len(raw) <= MAX_BYTES, "size")
    try:
        text = raw.decode("utf-8", errors="strict").replace("\r\n", "\n")
    except UnicodeError:
        raise IntakeError("invalid_markdown") from None
    req("\r" not in text, "invalid_markdown")
    parts = text.split("\n", 5)
    req(len(parts) == 6 and parts[0] == MARKER
        and parts[1] == "```json" and parts[3] == "```" and parts[4] == "",
        "invalid_markdown")
    header_raw = parts[2].encode("utf-8")
    req(0 < len(header_raw) <= MAX_HEADER_BYTES, "size")
    header = parse(header_raw)
    body = parts[5]
    req(0 < len(body.encode("utf-8")) <= MAX_BODY_BYTES, "size")
    safe_text(body, MAX_BODY_BYTES, allow_multiline=True)
    return header, body


def digest_post(header, body):
    # Not a raw Dropbox content hash. Header order/whitespace and CRLF
    # representation normalize; body bytes after LF normalization are kept.
    return canonical_digest({"header": header, "body": body})


def validate_window(header, previous_evaluation_at):
    kind = header["kind"]
    created = utc(header["created_at"])
    if kind == "letter":
        req(header["window"] is None and previous_evaluation_at is None, "window")
        return None, None
    keys(header["window"], ("start", "end"))
    start, end = utc(header["window"]["start"]), utc(header["window"]["end"])
    req(start < end <= created and end-start <= MAX_AGE and created-end <= MAX_AGE, "window")
    today = (created if header["revision"] == 1 else end).astimezone(JST).date()
    midnight = dt.datetime.combine(today, dt.time.min, JST).astimezone(UTC)
    if kind == "morning":
        req(previous_evaluation_at is None and start == midnight-MAX_AGE and end == midnight,
            "window")
    elif kind == "evening":
        req(previous_evaluation_at is None and start == midnight and end.astimezone(JST).date() == today,
            "window")
    else:
        req(previous_evaluation_at is not None, "previous_evaluation_missing")
        prior = utc(previous_evaluation_at)
        req(prior < end and end.astimezone(JST).date() == today
            and start == max(prior, midnight), "previous_evaluation_mismatch")
    return start, end


def validate_source_coverage(entry, end, created):
    keys(entry, ("status", "method", "checked_at", "query", "n_checked"))
    req(entry["status"] in ("complete", "partial", "unavailable")
        and entry["method"] in ("direct", "indexed", "none"), "coverage_conflict")
    req(end <= utc(entry["checked_at"]) <= created, "invalid_checked_at")
    integer(entry["n_checked"], 0, 10000)
    # An unavailable provider did not execute a query; allow the exact empty
    # string only in that explicit state. All usable/nonempty queries stay strict.
    if not (type(entry["query"]) is str and entry["query"] == ""
            and entry["status"] == "unavailable" and entry["method"] == "none"
            and entry["n_checked"] == 0):
        # The negotiated capacity policy uses the existing aggregate header
        # byte and complexity ceilings, not a 500-codepoint field quota.
        safe_text(entry["query"], MAX_HEADER_BYTES if source_policy_for(created) == "v2.2" else 500)
    if entry["status"] == "unavailable":
        req(entry["method"] == "none" and entry["n_checked"] == 0, "coverage_conflict")
    elif entry["status"] == "complete":
        req(entry["method"] == "direct", "coverage_conflict")
    else:
        req(entry["method"] in ("direct", "indexed"), "coverage_conflict")


def source_id(url):
    p = urlsplit(url)
    if p.hostname in ("x.com", "www.x.com", "twitter.com", "www.twitter.com"):
        return "x:" + p.path.strip("/").split("/")[-1]
    return "web:" + url


def validate_item(item, start, end, coverage):
    keys(item, ("item_id", "axis", "title", "evidence_kind", "event_at",
                "trending_at", "trending_reason", "original_sources"))
    valid_uuid(item["item_id"])
    req(item["axis"] in AXES)
    safe_text(item["title"], 240)
    req(item["evidence_kind"] in ("official", "x_user_report", "unverified"))
    if item["event_at"] is not None:
        req(utc(item["event_at"]) <= end, "event_time")
    trending = item["trending_at"]
    if trending is None:
        req(item["trending_reason"] is None, "trending")
    else:
        req(start <= utc(trending) < end, "trending")
        safe_text(item["trending_reason"], 400)
    sources = item["original_sources"]
    req(type(sources) is list and 1 <= len(sources) <= MAX_SOURCES, "source_missing")
    seen = set()
    kinds = {"official_web": set(), "x": set()}
    recent = False
    official = False
    x_user = False
    for source in sources:
        keys(source, ("url", "published_at", "source_role"))
        req(source["source_role"] in ("official", "user", "unknown"))
        u = source["url"]
        req(type(u) is str, "invalid_url")
        try:
            host = urlsplit(u).hostname
        except ValueError:
            raise IntakeError("invalid_url") from None
        is_x = host in ("x.com", "www.x.com", "twitter.com", "www.twitter.com")
        public_https_url(u, x=is_x)
        source_type = "x" if is_x else "official_web"
        req(coverage[source_type]["status"] != "unavailable", "coverage_conflict")
        published = utc(source["published_at"])
        req(published < end, "source_time")
        recent = recent or start <= published
        official = official or source["source_role"] == "official"
        x_user = x_user or (is_x and source["source_role"] == "user")
        sid = source_id(u)
        req(sid not in seen, "duplicate_source")
        seen.add(sid)
        kinds[source_type].add(sid)
    req(recent or trending is not None, "source_outside_window")
    if item["evidence_kind"] == "official":
        req(official, "evidence_conflict")
    elif item["evidence_kind"] == "x_user_report":
        req(x_user and not official, "evidence_conflict")
    return kinds


# Only the trusted host/CLI can opt into the negotiated contract. The payload
# cannot choose its own rule. A cutoff preserves the old rule for older issues,
# including archived originals subsequently read under the new CLI.
_V21_EFFECTIVE_AT = ContextVar("v21_effective_at", default=None)
_V22_EFFECTIVE_AT = ContextVar("v22_effective_at", default=None)

@contextmanager
def source_policy(effective_at=None, *, capacity_effective_at=None):
    cutoff = None if effective_at is None else utc(effective_at)
    capacity = None if capacity_effective_at is None else utc(capacity_effective_at)
    req(capacity is None or (cutoff is not None and capacity > cutoff), "invalid_source_policy")
    token = _V21_EFFECTIVE_AT.set(cutoff)
    token2 = _V22_EFFECTIVE_AT.set(capacity)
    try:
        yield
    finally:
        _V22_EFFECTIVE_AT.reset(token2)
        _V21_EFFECTIVE_AT.reset(token)

def source_policy_for(created):
    cutoff = _V21_EFFECTIVE_AT.get()
    capacity = _V22_EFFECTIVE_AT.get()
    if capacity is not None and created >= capacity:
        return "v2.2"
    return "v2.1" if cutoff is not None and created >= cutoff else "v2"

def capacity_policy(header):
    return source_policy_for(utc(header["created_at"])) == "v2.2"

def selection_limit(header):
    # With a validated V2.2 post, actual available items (already bounded by
    # raw bytes, header bytes, and structural nodes) replace the old cap.
    if header["kind"] == "letter":
        return MAX_ITEMS  # existing non-news handling retains empty-only rule
    return len(header["news"]["items"]) if capacity_policy(header) else MAX_ITEMS

def source_count_diagnostics(v):
    # Validated structure only. Counts cannot establish individual source reads.
    h = v["header"]
    req(h["kind"] != "letter", "letter_news")
    coverage = h["news"]["coverage"]
    seen = {a: {p: set() for p in ("official_web", "x")} for a in AXES}
    refs = {a: {p: 0 for p in ("official_web", "x")} for a in AXES}
    for item in h["news"]["items"]:
        axis = item["axis"]
        for src in item["original_sources"]:
            sid = source_id(src["url"])
            provider = "x" if sid.startswith("x:") else "official_web"
            seen[axis][provider].add(sid)
            refs[axis][provider] += 1
    return {"validation_policy": source_policy_for(utc(h["created_at"])),
            "source_retrieval_proven_by_counts": False,
            "axes": {a: {p: {"n_checked": coverage[a][p]["n_checked"],
                              "unique_citations": len(seen[a][p]),
                              "citation_references": refs[a][p],
                              "n_checked_less_than_unique_citations":
                              coverage[a][p]["n_checked"] < len(seen[a][p])}
                          for p in ("official_web", "x")} for a in AXES}}

def validate_news(news, start, end, created):
    strict_source_counts = source_policy_for(created) == "v2"
    keys(news, ("coverage", "items"))
    coverage = news["coverage"]
    keys(coverage, AXES)
    for axis in AXES:
        ac = coverage[axis]
        keys(ac, ("official_web", "x", "omitted_count", "outcome"))
        for provider in ("official_web", "x"):
            validate_source_coverage(ac[provider], end, created)
        if ac["omitted_count"] is not None:
            integer(ac["omitted_count"], 0, 100000)
        req(ac["outcome"] in ("items", "no_news", "unavailable"), "coverage_conflict")
    items = news["items"]
    req(type(items) is list and (source_policy_for(created) == "v2.2" or len(items) <= MAX_ITEMS), "item_limit")
    all_ids = set()
    counts = {axis: 0 for axis in AXES}
    seen = {axis: {"official_web": set(), "x": set()} for axis in AXES}
    for item in items:
        req(type(item) is dict and item.get("axis") in AXES)
        axis = item["axis"]
        src = validate_item(item, start, end, coverage[axis])
        req(item["item_id"] not in all_ids, "duplicate_item")
        all_ids.add(item["item_id"])
        counts[axis] += 1
        for provider in ("official_web", "x"):
            if strict_source_counts:
                req(not (src[provider] & seen[axis][provider]), "duplicate_source")
            seen[axis][provider] |= src[provider]
    for axis in AXES:
        ac = coverage[axis]
        if strict_source_counts:
            req(all(ac[p]["n_checked"] >= len(seen[axis][p]) for p in ("official_web", "x")),
                "coverage_conflict")
        complete = all(ac[p]["status"] == "complete" for p in ("official_web", "x"))
        expected = "items" if counts[axis] else (
                   "no_news" if complete and ac["omitted_count"] == 0 else "unavailable")
        req(ac["outcome"] == expected, "coverage_conflict")


def validate_metadata(metadata, expected_path, created, now):
    keys(metadata, ("path", "file_id", "rev", "server_modified"))
    req(metadata["path"] == expected_path, "path_mismatch")
    valid_drop_id(metadata["file_id"])
    valid_rev(metadata["rev"])
    modified = metadata_time(metadata["server_modified"])
    req(created <= modified <= now and modified-created <= MAX_AGE, "metadata_time")


def validate_post(raw, metadata_before, metadata_after, now, *,
                  expected_recipient, previous_evaluation_at=None, historical=False):
    req(isinstance(now, dt.datetime) and now.tzinfo is not None)
    req(type(historical) is bool and expected_recipient in ROLES)
    now = now.astimezone(UTC)
    req(metadata_before == metadata_after, "metadata_changed")
    h, body = parse_markdown(raw)
    keys(h, ("schema_version", "post_id", "revision", "supersedes", "kind",
             "sender", "recipient", "created_at", "window", "reply_to", "news"))
    integer(h["schema_version"], 2, 2)
    valid_uuid(h["post_id"])
    revision = integer(h["revision"], 1, 99)
    req(h["kind"] in KINDS and h["sender"] in ROLES and h["recipient"] in ROLES
        and h["sender"] != h["recipient"] and h["recipient"] == expected_recipient,
        "wrong_recipient")
    created = utc(h["created_at"])
    req(created <= now, "future")
    if not historical:
        req(now-created <= post_age(h["kind"]), "stale")
    if revision == 1:
        req(h["supersedes"] is None, "correction")
    else:
        previous = h["supersedes"]
        keys(previous, ("revision", "file_id", "rev", "content_sha256"))
        req(integer(previous["revision"], 1, 98) == revision-1, "correction")
        valid_drop_id(previous["file_id"])
        valid_rev(previous["rev"])
        valid_sha(previous["content_sha256"])
    start, end = validate_window(h, previous_evaluation_at)
    if h["kind"] == "letter":
        req(h["news"] is None, "letter_news")
        if h["reply_to"] is not None:
            keys(h["reply_to"], ("post_id", "revision"))
            valid_uuid(h["reply_to"]["post_id"])
            integer(h["reply_to"]["revision"], 1, 99)
            req(h["reply_to"]["post_id"] != h["post_id"], "reply_conflict")
    else:
        req(h["reply_to"] is None, "reply_conflict")
        validate_news(h["news"], start, end, created)
    path = inbox_path(h["recipient"], h["kind"], h["post_id"], revision)
    validate_metadata(metadata_before, path, created, now)
    return {"header": h, "body": body, "source": dict(metadata_before),
            "content_sha256": digest_post(h, body), "historical": historical}


def verify_previous(v, previous):
    h = v["header"]
    if h["revision"] == 1:
        req(previous is None, "correction")
        return
    req(previous is not None, "previous_missing")
    older, s, link = previous["header"], previous["source"], h["supersedes"]
    req(all(h[k] == older[k] for k in ("post_id", "kind", "sender", "recipient", "window", "reply_to"))
        and older["revision"] == h["revision"]-1 and link["revision"] == older["revision"]
        and link["file_id"] == s["file_id"] and link["rev"] == s["rev"]
        and link["content_sha256"] == previous["content_sha256"]
        and v["source"]["file_id"] != s["file_id"]
        and utc(h["created_at"]) >= utc(older["created_at"]), "correction")


def verify_reply(v, reply_target):
    h = v["header"]
    link = h["reply_to"]
    if link is None:
        req(reply_target is None, "reply_conflict")
        return
    req(reply_target is not None, "reply_missing")
    target = reply_target["header"]
    req(h["kind"] == "letter" and target["kind"] == "letter"
        and link["post_id"] == target["post_id"] and link["revision"] == target["revision"]
        and target["sender"] == h["recipient"] and target["recipient"] == h["sender"]
        and utc(target["created_at"]) <= utc(h["created_at"]), "reply_conflict")


def identity(v):
    h, s = v["header"], v["source"]
    fields = {k: h[k] for k in ("schema_version", "post_id", "revision", "kind", "sender", "recipient")}
    fields |= {"source_file_id": s["file_id"], "source_rev": s["rev"],
               "source_server_modified": metadata_time(s["server_modified"]).isoformat(timespec="microseconds").replace("+00:00","Z"),
               "content_sha256": v["content_sha256"]}
    return fields | {"delivery_id": str(uuid.uuid5(RECEIPT_NS, canonical_digest(fields)))}


# Shared records use a closed vocabulary, never model reasons/free private context.
ACTIONS = {
    "report": ("new_relevant", "material_update", "correction"),
    "skip": ("already_reported", "outside_interest", "minor_change", "no_news", "unavailable", "insufficient_evidence"),
    "letter_received": ("received",),
    "hold": ("insufficient_evidence", "previous_missing", "reply_missing", "requires_user_decision")
}


def make_decision(v, action, reason, verification, decided_at, *, selected_item_ids=None):
    d = identity(v) | {"state":"decided", "action":action, "reason":reason,
                       "independent_verification":verification, "decided_at":decided_at,
                       "selected_item_ids":[] if selected_item_ids is None else selected_item_ids}
    verify_decision(v, d)
    return d


def same_identity(v, obj, extra):
    expected = identity(v)
    keys(obj, set(expected) | set(extra))
    req(all(obj[k] == val and type(obj[k]) is type(val) for k,val in expected.items()),
        "receipt_conflict")


def verify_decision(v, d):
    same_identity(v, d, ("state", "action", "reason", "independent_verification", "decided_at", "selected_item_ids"))
    req(d["state"] == "decided" and type(d["action"]) is str and d["action"] in ACTIONS
        and d["reason"] in ACTIONS[d["action"]], "invalid_decision")
    req(d["independent_verification"] in ("not_done", "confirmed", "inconclusive"), "invalid_decision")
    kind = v["header"]["kind"]
    selected = d["selected_item_ids"]
    req(type(selected) is list and len(selected) <= selection_limit(v["header"]), "invalid_decision")
    for item_id in selected:
        valid_uuid(item_id)
    req(len(set(selected)) == len(selected), "invalid_decision")
    if kind == "letter":
        req(d["action"] in ("letter_received", "hold") and not selected, "letter_no_auto_action")
    else:
        req(d["action"] != "letter_received", "invalid_decision")
        if d["action"] == "report":
            req(d["independent_verification"] == "confirmed" and bool(selected),
                "verification_required")
            req(set(selected) <= {i["item_id"] for i in v["header"]["news"]["items"]}, "invalid_decision")
        else:
            req(not selected, "invalid_decision")
    req(utc(d["decided_at"]) >= metadata_time(v["source"]["server_modified"]), "receipt_time")


def make_claim(v, d, attempt_id, claimed_at):
    verify_decision(v, d)
    req(d["action"] == "report", "not_selected")
    valid_uuid(attempt_id)
    req(not v["historical"] and utc(d["decided_at"]) <= utc(claimed_at)
        <= utc(v["header"]["created_at"])+MAX_AGE, "claim_time")
    return identity(v) | {"state":"claimed", "decision_sha256":canonical_digest(d),
                          "attempt_id":attempt_id, "claimed_at":claimed_at}


def verify_claim(v, d, c):
    verify_decision(v, d)
    req(d["action"] == "report", "not_selected")
    same_identity(v, c, ("state","decision_sha256","attempt_id","claimed_at"))
    valid_uuid(c["attempt_id"])
    req(c["state"] == "claimed" and c["decision_sha256"] == canonical_digest(d),
        "receipt_conflict")
    req(utc(d["decided_at"]) <= utc(c["claimed_at"]) <= utc(v["header"]["created_at"])+MAX_AGE,
        "claim_time")


def make_ack(v, d, claim, acknowledged_at):
    verify_decision(v, d)
    if d["action"] == "report":
        req(claim is not None, "claim_missing")
        verify_claim(v, d, claim)
        result, claim_hash = "reported", canonical_digest(claim)
        last = utc(claim["claimed_at"])
    else:
        req(d["action"] in ("skip","letter_received") and claim is None, "not_selected")
        result, claim_hash = "received_no_send", None
        last = utc(d["decided_at"])
    req(utc(acknowledged_at) >= last, "receipt_time")
    return identity(v) | {"state":"acknowledged", "decision_sha256":canonical_digest(d),
                        "claim_sha256":claim_hash, "result":result, "acknowledged_at":acknowledged_at}


def verify_ack(v, d, claim, ack):
    same_identity(v, ack, ("state","decision_sha256","claim_sha256","result","acknowledged_at"))
    req(ack == make_ack(v, d, claim, ack["acknowledged_at"]), "receipt_conflict")


def intake_decision(v, *, now, previous=None, reply_target=None, decision=None,
                    claim=None, ack=None, fresh_claim_verified=False, local_attempt_id=None):
    """Pure decision. External adapter must prove absence/exclusive creation,
    consume a single live claim before send, keep actual IDs only privately.
    No retry/response is authorized by the document itself.
    """
    req(isinstance(now, dt.datetime) and now.tzinfo is not None)
    verify_previous(v, previous)
    verify_reply(v, reply_target)
    fresh = (not v["historical"] and utc(v["header"]["created_at"]) <= now.astimezone(UTC)
             <= utc(v["header"]["created_at"])+post_age(v["header"]["kind"]))
    if decision is None:
        req(claim is None and ack is None and not fresh_claim_verified and local_attempt_id is None,
            "receipt_conflict")
        return "prepare_decision" if fresh else "observe_only"
    verify_decision(v, decision)
    if ack is not None:
        verify_ack(v, decision, claim, ack)
        return "already_acknowledged"
    if decision["action"] == "hold":
        req(claim is None, "receipt_conflict")
        return "hold"
    if decision["action"] in ("skip", "letter_received"):
        req(claim is None and not fresh_claim_verified and local_attempt_id is None, "receipt_conflict")
        return "prepare_ack" if fresh else "observe_only"
    if claim is None:
        req(not fresh_claim_verified and local_attempt_id is None, "receipt_conflict")
        return "prepare_claim" if fresh else "observe_only"
    verify_claim(v, decision, claim)
    if fresh and fresh_claim_verified is True and local_attempt_id == claim["attempt_id"]:
        return "dispatch_once"
    return "observe_only"


def duplicate_hits(v, history):
    """Exact source/item candidates only, not automated semantic decision.
    Caller supplies previously validated posts with verified decisions/acks.
    """
    h = v["header"]
    out = {}
    if h["news"] is None:
        return out
    for older, decision, claim, ack in history:
        verify_ack(older, decision, claim, ack)
        if ack["result"] != "reported" or older["header"]["news"] is None:
            continue
        for item in h["news"]["items"]:
            for before in older["header"]["news"]["items"]:
                if before["item_id"] not in decision["selected_item_ids"]:
                    continue
                overlap = {source_id(s["url"]) for s in item["original_sources"]} & {
                           source_id(s["url"]) for s in before["original_sources"]}
                if item["item_id"] == before["item_id"] or overlap:
                    out.setdefault(item["item_id"], []).append({
                        "post_id":older["header"]["post_id"],
                        "revision":older["header"]["revision"], "item_id":before["item_id"],
                        "signals":(["item_id"] if item["item_id"] == before["item_id"] else []) +
                                  (["source"] if overlap else [])})
    return out
