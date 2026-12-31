#!/usr/bin/env python3
"""Offline bounded policy review. Synthetic data only; never writes a live policy."""
import argparse
import hashlib
import itertools
import json
from pathlib import Path
from evaluate import (validate, parse_json, baseline, Invalid, NORMAL, UNREAD,
                      FEATURES, GATES, FILE, score)

SCHEMA = "contextual-policy-proposal/v1"
POLICIES = ("keep", "busy_preserve_calm", "busy_still")


def canonical(value):
    return json.dumps(value, ensure_ascii=False, sort_keys=True,
                      separators=(",", ":"), allow_nan=False).encode("utf-8")


def digest(value):
    return hashlib.sha256(canonical(value)).hexdigest()


def apply_policy(c, policy):
    if policy not in POLICIES:
        raise Invalid("unknown_policy")
    original = baseline(c)
    if c["gate"] != "eligible" or c["context"] != "NormalIdle" or not c["features"]:
        return original
    if policy == "busy_still":
        return None
    if policy == "busy_preserve_calm" and original != "IdleBlink":
        return None
    return original


def metrics(rows, policy):
    choices = {c["id"]: apply_policy(c, policy) for c in rows}
    return {
        "preference": score(rows, choices),
        "changed": sum(choices[c["id"]] != baseline(c) for c in rows),
        "new_actions": sum(baseline(c) is None and choices[c["id"]] is not None for c in rows),
        "actions": sum(v is not None for v in choices.values()),
        "nonbusy_or_unread_changes": sum(choices[c["id"]] != baseline(c) for c in rows
                 if not c["features"] or c["context"] != "NormalIdle" or c["gate"] != "eligible"),
        "unoffered": sum(choices[c["id"]] not in c["eligible"] for c in rows),
    }


def training_packet(rows):
    if not rows or any(c["split"] != "train" for c in rows):
        raise Invalid("train_only")
    # Aggregate synthetic train evidence; no cases, holdout, raw user information
    # or execution/configuration data go into a proposal request.
    return {"schema": SCHEMA,
            "allowed_policies": list(POLICIES),
            "objective": "increase synthetic preference without new actions; minimize changed choices",
            "train_digest": digest(rows),
            "scores": {p: metrics(rows, p) for p in POLICIES}}


def reference_proposal(packet):
    # Deterministic control, NOT a Hermes response.
    winner = max(POLICIES, key=lambda p: (
        packet["scores"][p]["preference"]["numerator"],
        -packet["scores"][p]["changed"]))
    return {"schema": SCHEMA, "train_digest": packet["train_digest"], "policy": winner}


def parse_proposal(raw, packet):
    if type(raw) is not str or len(raw.encode("utf-8")) > 1024:
        raise Invalid("proposal_size")
    d = parse_json(raw)
    if type(d) is not dict or set(d) != {"schema", "train_digest", "policy"}:
        raise Invalid("proposal_schema")
    if d["schema"] != SCHEMA or d["train_digest"] != packet["train_digest"]:
        raise Invalid("proposal_stale")
    if type(d["policy"]) is not str or d["policy"] not in POLICIES:
        raise Invalid("proposal_policy")
    return d


def sweep():
    count = 0
    for context, catalog in (("NormalIdle", NORMAL), ("UnreadIdle", UNREAD)):
        names = list(catalog)
        for bits in itertools.product((False, True), repeat=len(names)):
            eligible = [name for name, bit in zip(names, bits) if bit] + [None]
            slots = range(200 if context == "UnreadIdle" else sum(catalog[x] for x in eligible if x is not None)+1)
            for slot, flags in itertools.product(slots, itertools.product((False, True), repeat=len(FEATURES))):
                c = {"gate": "eligible", "context": context, "eligible": eligible,
                     "slot": slot, "features": [f for f, bit in zip(sorted(FEATURES), flags) if bit]}
                for p in POLICIES:
                    b, v = baseline(c), apply_policy(c, p)
                    if (v not in eligible or (v is not None and v != b) or
                        ((context != "NormalIdle" or not c["features"]) and v != b) or
                        (p == "keep" and v != b)):
                        raise Invalid("sweep_invariant")
                    count += 1
        for gate in GATES - {"eligible"}:
            for flags in itertools.product((False, True), repeat=len(FEATURES)):
                c = {"gate": gate, "context": context, "eligible": [None], "slot": 0,
                     "features": [f for f, bit in zip(sorted(FEATURES), flags) if bit]}
                for p in POLICIES:
                    if apply_policy(c, p) is not None:
                        raise Invalid("gated_action")
                    count += 1
    return count


def review(cases, raw=None):
    validate(cases)
    train = [c for c in cases if c["split"] == "train"]
    holdout = [c for c in cases if c["split"] == "holdout"]
    packet = training_packet(train)
    generated = raw is None
    proposal = parse_proposal(json.dumps(reference_proposal(packet)) if generated else raw, packet)
    p = proposal["policy"]
    m_train, m_hold = metrics(train, p), metrics(holdout, p)
    b_train, b_hold = metrics(train, "keep"), metrics(holdout, "keep")
    # No individual previously acceptable choice may become unacceptable.
    regressions = [c["id"] for c in cases if baseline(c) in c["preferred"]
                   and apply_policy(c,p) not in c["preferred"]]
    checks = sweep()
    eligible_for_review = (p != "keep" and not regressions and
        m_train["preference"]["numerator"] > b_train["preference"]["numerator"] and
        m_hold["preference"]["numerator"] > b_hold["preference"]["numerator"] and
        all(not m[key] for m in (m_train, m_hold)
            for key in ("new_actions", "nonbusy_or_unread_changes", "unoffered")))
    return {"proposal_source": "deterministic_reference" if generated else "supplied_unverified",
            "proposal": proposal, "training_packet": packet,
            "holdout_digest": digest(holdout), "train": m_train, "holdout": m_hold,
            "holdout_baseline": b_hold, "regressions": regressions, "sweep_assertions": checks,
            "recommendation": "eligible_for_human_review" if eligible_for_review else "retain_baseline",
            "authorization": "none", "live_policy_written": False,
            "caveat": "Prior cases and preference labels are known synthetic examples, not blind human feedback or Hermes execution."}


def self_test(cases):
    train = [c for c in cases if c["split"] == "train"]
    packet = training_packet(train)
    result = review(cases)
    assert result["proposal"]["policy"] == "busy_preserve_calm"
    assert result["sweep_assertions"] == 6480
    busy_blink = dict(cases[3], slot=0)
    assert baseline(busy_blink) == "IdleBlink"
    assert apply_policy(busy_blink, "busy_preserve_calm") == "IdleBlink"
    assert apply_policy(busy_blink, "busy_still") is None
    busy_still = dict(cases[3], slot=6)
    assert baseline(busy_still) is None
    assert apply_policy(busy_still, "busy_preserve_calm") is None
    assert result["holdout"]["preference"]["numerator"] == 12
    assert result["holdout_baseline"]["preference"]["numerator"] == 9
    assert result["live_policy_written"] is False and result["authorization"] == "none"
    for bad in [
        '{"schema":"contextual-policy-proposal/v1","train_digest":"x","policy":"keep"}',
        json.dumps({**reference_proposal(packet), "policy": "execute"}),
        json.dumps({**reference_proposal(packet), "tool": "anything"}),
        json.dumps(reference_proposal(packet)).replace('"policy":', '"policy":"keep","policy":'),
        "x" * 1025,
    ]:
        try:
            parse_proposal(bad, packet)
        except (ValueError, TypeError):
            pass
        else:
            raise AssertionError("invalid proposal accepted")
    try:
        training_packet(cases)
    except Invalid:
        pass
    else:
        raise AssertionError("holdout leak")
    keep = review(cases, json.dumps({**reference_proposal(packet), "policy": "keep"}))
    assert keep["recommendation"] == "retain_baseline"
    assert result["recommendation"] == "eligible_for_human_review"
    print("PASS: proposal schema, digest, holdout split, noninterference and review-only sweep",
          result["sweep_assertions"])


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    group = ap.add_mutually_exclusive_group()
    group.add_argument("--self-test", action="store_true")
    group.add_argument("--train-packet", action="store_true")
    group.add_argument("--proposal", type=Path, help="Review an externally supplied, untrusted JSON proposal")
    args = ap.parse_args()
    cases = validate(parse_json(FILE.read_text(encoding="utf-8")))
    if args.self_test:
        self_test(cases)
    elif args.train_packet:
        print(json.dumps(training_packet([c for c in cases if c["split"] == "train"]), indent=2))
    else:
        if args.proposal and args.proposal.stat().st_size > 1024:
            raise Invalid("proposal_size")
        print(json.dumps(review(cases, args.proposal.read_text(encoding="utf-8") if args.proposal else None), indent=2))


if __name__ == "__main__":
    main()
