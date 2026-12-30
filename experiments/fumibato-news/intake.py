"""Pure, offline M81 newspaper intake. Input comes only through authorized
official Dropbox connectors; never reads files/network in this module.
Canonical digest is over parsed, strictly validated edition JSON.
"""
from __future__ import annotations

import datetime as dt
import hashlib
import ipaddress
import json
import re
import unicodedata
import uuid
from urllib.parse import urlsplit
from zoneinfo import ZoneInfo

ROOT = "/久乃銑泉/HagoromoChanExchange/FumibatoNews"
SCHEMA_VERSION = 1
MAX_BYTES = 65536
MAX_DEPTH = 12
MAX_NODES = 2500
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
RECEIPT_NS = uuid.UUID("9871f8d5-a299-4f50-97ed-0cb41d1b907e")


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


def edition_key(day, revision):
    date(day)
    integer(revision, 1, 99)
    return f"news-{day}-r{revision:02d}"


def edition_path(day, revision):
    return f"{ROOT}/editions/{edition_key(day, revision)}.json"


def decision_path(day, revision):
    return f"{ROOT}/receipts/{edition_key(day, revision)}-decision.json"


def claim_path(day, revision, item_id):
    valid_uuid(item_id)
    return f"{ROOT}/receipts/{edition_key(day, revision)}-{item_id}-claim.json"


def sent_path(day, revision, item_id):
    valid_uuid(item_id)
    return f"{ROOT}/receipts/{edition_key(day, revision)}-{item_id}-sent.json"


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


def validate_coverage(coverage, start, end, generated):
    keys(coverage, ("official_web", "x"))
    for entry in coverage.values():
        keys(entry, ("status", "method", "checked_at", "query", "n_checked"))
        req(entry["status"] in ("complete", "partial", "unavailable"))
        checked = utc(entry["checked_at"])
        req(start <= checked <= generated and checked >= end, "invalid_checked_at")
        safe_text(entry["query"], 500)
        integer(entry["n_checked"], 0, 10000)
        req(entry["method"] in ("direct", "indexed", "none"), "coverage_conflict")
        if entry["status"] == "unavailable":
            req(entry["n_checked"] == 0 and entry["method"] == "none", "coverage_conflict")
        elif entry["status"] == "complete":
            req(entry["method"] == "direct", "coverage_conflict")
        else:
            req(entry["method"] in ("direct", "indexed"), "coverage_conflict")


def validate_item(item, start, end, coverage):
    keys(item, ("item_id", "topic", "title", "summary", "published_at",
                "event_at", "evidence_kind", "official_url", "x_posts"))
    valid_uuid(item["item_id"])
    req(item["topic"] in ("ai", "dev-tools", "software"))
    safe_text(item["title"], 240)
    safe_text(item["summary"], 2000, allow_multiline=True)
    source_time(item["published_at"], start, end)
    if item["event_at"] is not None:
        req(utc(item["event_at"]) <= end, "event_time")
    req(item["evidence_kind"] in ("official", "x_user_report", "unverified"))
    if item["official_url"] is not None:
        public_https_url(item["official_url"])
        req(coverage["official_web"]["status"] != "unavailable", "coverage_conflict")
    req(type(item["x_posts"]) is list and len(item["x_posts"]) <= 3)
    seen = set()
    for post in item["x_posts"]:
        keys(post, ("url", "published_at", "source_role"))
        req(post["source_role"] in ("official", "user", "unknown"))
        u = public_https_url(post["url"], x=True)
        source_time(post["published_at"], start, end)
        stable_id = urlsplit(u).path.strip("/").split("/")[-1]
        req(stable_id not in seen, "duplicate_source")
        seen.add(stable_id)
    req(not item["x_posts"] or coverage["x"]["status"] != "unavailable",
        "coverage_conflict")
    req(item["official_url"] is not None or bool(item["x_posts"]), "source_missing")
    if item["evidence_kind"] == "official":
        req(item["official_url"] is not None or any(p["source_role"] == "official"
             and p["published_at"] == item["published_at"] for p in item["x_posts"]), "evidence_conflict")
    elif item["evidence_kind"] == "x_user_report":
        req(item["official_url"] is None and any(p["source_role"] == "user"
             and p["published_at"] == item["published_at"] for p in item["x_posts"]), "evidence_conflict")
    elif item["official_url"] is None:
        req(any(p["published_at"] == item["published_at"] for p in item["x_posts"]), "evidence_conflict")
    return seen


def validate_metadata(metadata, expected_path, generated, now):
    keys(metadata, ("path", "file_id", "rev", "server_modified"))
    req(metadata["path"] == expected_path, "path_mismatch")
    valid_drop_id(metadata["file_id"])
    valid_rev(metadata["rev"])
    modified = metadata_time(metadata["server_modified"])
    # Exact source read-back metadata, not a publisher-provided assertion.
    req(generated <= modified <= now, "metadata_time")


def validate_edition(raw, metadata, metadata_after, now):
    """Return validated edition plus source identity/digest. now is aware UTC."""
    req(isinstance(now, dt.datetime) and now.tzinfo is not None)
    req(metadata == metadata_after, "metadata_changed")
    now = now.astimezone(UTC)
    ed = parse(raw)
    keys(ed, ("schema_version", "publisher", "edition_date", "revision", "supersedes",
              "generated_at", "window_start", "window_end", "coverage", "outcome", "items"))
    integer(ed["schema_version"], SCHEMA_VERSION, SCHEMA_VERSION)
    req(ed["publisher"] == "文鳩")
    day = date(ed["edition_date"])
    revision = integer(ed["revision"], 1, 99)
    generated, start, end = map(utc, (ed["generated_at"], ed["window_start"], ed["window_end"]))
    req(start < end <= generated <= now and end - start <= dt.timedelta(days=7)
        and day == end.astimezone(JST).date()
        and generated - end <= dt.timedelta(hours=24), "window")
    if revision == 1:
        req(ed["supersedes"] is None, "correction")
    else:
        previous = ed["supersedes"]
        keys(previous, ("rev", "file_id", "revision", "content_sha256", "reason"))
        req(integer(previous["revision"], 1, 98) == revision-1, "correction")
        valid_drop_id(previous["file_id"])
        valid_rev(previous["rev"])
        valid_sha(previous["content_sha256"])
        safe_text(previous["reason"], 500)
    validate_coverage(ed["coverage"], start, end, generated)
    req(ed["outcome"] in ("items", "no_news", "unavailable"))
    req(type(ed["items"]) is list and len(ed["items"]) <= 3)
    all_complete = all(v["status"] == "complete" for v in ed["coverage"].values())
    if ed["items"]:
        req(ed["outcome"] == "items")
    elif all_complete:
        req(ed["outcome"] == "no_news", "coverage_conflict")
    else:
        req(ed["outcome"] == "unavailable", "coverage_conflict")
    item_ids, official, x_ids = set(), set(), set()
    for item in ed["items"]:
        current_x = validate_item(item, start, end, ed["coverage"])
        req(item["item_id"] not in item_ids and (item["official_url"] is None or item["official_url"] not in official)
            and not (current_x & x_ids), "duplicate_source")
        item_ids.add(item["item_id"])
        if item["official_url"] is not None:
            official.add(item["official_url"])
        x_ids |= current_x
    req(ed["coverage"]["official_web"]["n_checked"] >= len(official)
        and ed["coverage"]["x"]["n_checked"] >= len(x_ids), "coverage_conflict")
    expected = edition_path(ed["edition_date"], revision)
    validate_metadata(metadata, expected, generated, now)
    return {"edition": ed, "source": dict(metadata), "content_sha256": canonical_digest(ed)}


def identity(validated):
    e, s = validated["edition"], validated["source"]
    # ID intentionally binds semantic content AND exact source file/revision.
    fields = {"edition_date": e["edition_date"], "revision": e["revision"],
              "source_file_id": s["file_id"], "source_rev": s["rev"],
              "source_server_modified": metadata_time(s["server_modified"]).isoformat(timespec="microseconds").replace("+00:00","Z"),
              "content_sha256": validated["content_sha256"]}
    delivery_id = str(uuid.uuid5(RECEIPT_NS, canonical_digest(fields)))
    return {"schema_version": SCHEMA_VERSION, **fields, "delivery_id": delivery_id}


def verify_previous(current, previous):
    """Previous is prior independently validated edition, not inferred by filename."""
    e = current["edition"]
    if e["revision"] == 1:
        req(previous is None, "correction")
        return
    req(previous is not None, "previous_missing")
    before, source = previous["edition"], previous["source"]
    link = e["supersedes"]
    req(before["edition_date"] == e["edition_date"] and before["revision"] == e["revision"]-1
        and link["revision"] == before["revision"] and link["file_id"] == source["file_id"]
        and link["rev"] == source["rev"]
        and link["content_sha256"] == previous["content_sha256"]
        and current["source"]["file_id"] != source["file_id"]
        and utc(e["generated_at"]) >= utc(before["generated_at"]), "correction")


DECISIONS = {"report": ("new_relevant", "material_update", "correction"),
             "skip_duplicate": ("already_reported",),
             "skip_irrelevant": ("outside_interest",),
             "skip_unverified": ("insufficient_evidence",),
             "skip_low_priority": ("minor_change",)}


def make_decision(validated, items, decided_at):
    result = {**identity(validated), "state": "decided", "decided_at": decided_at,
              "items": items}
    verify_decision(validated, result)
    return result


def verify_decision(validated, decision):
    keys(decision, set(identity(validated)) | {"state", "decided_at", "items"})
    req(all(decision[k] == v and type(decision[k]) is type(v)
            for k, v in identity(validated).items()), "receipt_conflict")
    req(decision["state"] == "decided", "receipt_conflict")
    req(utc(decision["decided_at"]) >= metadata_time(validated["source"]["server_modified"]),
        "receipt_time")
    expected = {i["item_id"] for i in validated["edition"]["items"]}
    entries = decision["items"]
    req(type(entries) is list and len(entries) == len(expected), "decision_coverage")
    seen = set()
    for entry in entries:
        keys(entry, ("item_id", "action", "reason", "independent_verification"))
        valid_uuid(entry["item_id"])
        req(entry["item_id"] in expected and entry["item_id"] not in seen,
            "decision_coverage")
        seen.add(entry["item_id"])
        req(type(entry["action"]) is str and entry["action"] in DECISIONS, "invalid_decision")
        req(entry["reason"] in DECISIONS[entry["action"]], "invalid_decision")
        req(entry["independent_verification"] in ("not_done", "confirmed", "inconclusive"), "invalid_decision")
        if entry["action"] == "report":
            req(entry["independent_verification"] == "confirmed", "verification_required")


def report_identity(validated, decision, item_id):
    verify_decision(validated, decision)
    valid_uuid(item_id)
    req(any(i["item_id"] == item_id and i["action"] == "report"
            for i in decision["items"]), "not_selected")
    fields = identity(validated) | {"item_id": item_id,
                                    "decision_sha256": canonical_digest(decision)}
    return fields | {"notification_id": str(uuid.uuid5(RECEIPT_NS, canonical_digest(fields)))}


def duplicate_hits(validated, historical):
    """Exact evidence candidates, not proof of semantic identity/relevance.
    historical iterable = (validated prior edition, verified prior decision).
    Same item id, official URL, or X status ID are conservative cross-edition
    candidate signals. Caller decides corrections/repetition, not this function.
    """
    out = {}
    for older, older_decision in historical:
        verify_decision(older, older_decision)
        if older["content_sha256"] == validated["content_sha256"]:
            continue
        reported = {v["item_id"] for v in older_decision["items"] if v["action"] == "report"}
        for item in validated["edition"]["items"]:
            for old in older["edition"]["items"]:
                if old["item_id"] not in reported:
                    continue
                reasons = []
                if item["item_id"] == old["item_id"]:
                    reasons.append("item_id")
                if item["official_url"] is not None and item["official_url"] == old["official_url"]:
                    reasons.append("official_url")
                ids = lambda x: {urlsplit(p["url"]).path.strip("/").split("/")[-1]
                                 for p in x["x_posts"]}
                if ids(item) & ids(old):
                    reasons.append("x_post_id")
                if reasons:
                    out.setdefault(item["item_id"], []).append({
                        "edition_date": older["edition"]["edition_date"],
                        "revision": older["edition"]["revision"],
                        "item_id": old["item_id"], "signals": reasons})
    return out


def make_claim(validated, decision, item_id, attempt_id, claimed_at):
    valid_uuid(attempt_id)
    req(utc(claimed_at) >= utc(decision["decided_at"]), "claim_time")
    return {**report_identity(validated, decision, item_id), "state": "claimed",
            "attempt_id": attempt_id, "claimed_at": claimed_at}


def verify_claim(validated, decision, item_id, claim):
    expected = report_identity(validated, decision, item_id)
    keys(claim, set(expected) | {"state", "attempt_id", "claimed_at"})
    req(all(claim[k] == v and type(claim[k]) is type(v)
            for k, v in expected.items()), "receipt_conflict")
    req(claim["state"] == "claimed", "receipt_conflict")
    valid_uuid(claim["attempt_id"])
    req(utc(claim["claimed_at"]) >= utc(decision["decided_at"]), "claim_time")


def make_sent(validated, decision, item_id, claim, confirmed_at, evidence_id):
    verify_claim(validated, decision, item_id, claim)
    safe_text(evidence_id, 200)
    req(utc(confirmed_at) >= utc(claim["claimed_at"]), "receipt_time")
    return {**report_identity(validated, decision, item_id), "state": "sent",
            "attempt_id": claim["attempt_id"],
            "claim_sha256": canonical_digest(claim), "confirmed_at": confirmed_at,
            "evidence_id": evidence_id}


def verify_sent(validated, decision, item_id, claim, sent):
    verify_claim(validated, decision, item_id, claim)
    expected = report_identity(validated, decision, item_id)
    keys(sent, set(expected) | {"state", "attempt_id", "claim_sha256", "confirmed_at", "evidence_id"})
    req(all(sent[k] == v and type(sent[k]) is type(v) for k, v in expected.items())
        and sent["state"] == "sent" and sent["attempt_id"] == claim["attempt_id"]
        and sent["claim_sha256"] == canonical_digest(claim), "receipt_conflict")
    safe_text(sent["evidence_id"], 200)
    req(utc(sent["confirmed_at"]) >= utc(claim["claimed_at"]), "receipt_time")


def intake_decision(validated, *, previous=None, previous_decision=None, decision=None,
                    item_id=None, claim=None, sent=None,
                    fresh_claim_verified=False, local_attempt_id=None):
    """Pure decision; no external actions and no automatic importance judgment.
    Caller proves fresh exclusive official-plugin creation in this live attempt,
    exact path/content/readback and no prior claim. Consume transient claim
    ownership before dispatch; never reconstruct it after restart or ambiguity.
    Absence is known only from a successful official connector read.
    """
    verify_previous(validated, previous)
    if validated["edition"]["revision"] > 1:
        if previous_decision is None:
            return "observe_previous"
        verify_decision(previous, previous_decision)
    if decision is None:
        req(item_id is None and claim is None and sent is None
            and fresh_claim_verified is False and local_attempt_id is None,
            "receipt_conflict")
        return "prepare_decision"
    verify_decision(validated, decision)
    if item_id is None:
        req(claim is None and sent is None and fresh_claim_verified is False
            and local_attempt_id is None, "receipt_conflict")
        return "selected_items" if any(i["action"] == "report" for i in decision["items"]) else "complete_no_report"
    report_identity(validated, decision, item_id)
    if sent is not None:
        req(claim is not None, "receipt_conflict")
        verify_sent(validated, decision, item_id, claim, sent)
        return "already_sent"
    if claim is not None:
        verify_claim(validated, decision, item_id, claim)
        if fresh_claim_verified is True and local_attempt_id == claim["attempt_id"]:
            return "dispatch_once"
        return "observe_only"
    req(fresh_claim_verified is False and local_attempt_id is None, "receipt_conflict")
    return "prepare_claim"
