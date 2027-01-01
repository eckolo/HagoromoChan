#!/usr/bin/env python3
"""Independent inventory contract against the fixed actual trigger declaration.
Not a runtime quality test: fail on unseen, duplicated, missing or replaced IDs.
"""
import argparse
import json
from pathlib import Path
import re

GROUPS = {
    "mandatory_event": ("ConversationOpened", "ConversationClosed", "AssistantArrival", "SendFailed",
        "SendAccepted", "AppShutdown", "InitialReady", "MenuOpened", "MascotConversationOpened",
        "MascotConversationClosed"),
    "background": ("RestFallback", "IdleBackground", "ThinkingBackground", "UnreadBackground"),
    "optional_normal": ("IdleBlink", "IdleDoubleBlink", "IdleGlanceLeft", "IdleGlanceRight", "IdleBreeze"),
    "optional_unread": ("UnreadBlink",),
    "directed_gaze": ("CursorLook", "WindowLook"),
    "observed_reader": ("ReaderObserved",),
}
EXPECTED = tuple(x for group in GROUPS.values() for x in group)


def verify(source, idle_source):
    enum = re.search(r"internal enum MotionTriggerId\s*\{([^}]+)\}", source)
    if not enum:
        raise ValueError("missing enum")
    ids = [s.strip() for s in enum[1].split(",")]
    declared = re.findall(r"new\(MotionTriggerId\.(\w+),\s*ReactionPose\.", source)
    if any(len(x) != len(EXPECTED) or set(x) != set(EXPECTED) for x in (ids, declared)):
        raise ValueError("trigger inventory changed; classify and review before updating expectation")
    idle = re.findall(r"new\(MotionTriggerId\.(\w+),\s*\d+", idle_source)
    if tuple(idle) != GROUPS["optional_normal"] + GROUPS["optional_unread"]:
        raise ValueError("optional inventory changed")
    return {"groups": {k:list(v) for k,v in GROUPS.items()}, "trigger_count":len(EXPECTED),
            "optional_count":len(idle), "coverage": "classification only; not runtime selection quality"}


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("trigger_source", type=Path)
    p.add_argument("idle_source", type=Path)
    p.add_argument("--self-test",action="store_true")
    a=p.parse_args()
    trigger=a.trigger_source.read_text(encoding="utf-8")
    idle=a.idle_source.read_text(encoding="utf-8")
    result=verify(trigger,idle)
    if a.self_test:
        for s, i in (
            (trigger.replace("ReaderObserved }","ReaderObserved, ExtraObserved }"),idle),
            (trigger.replace("new(MotionTriggerId.ReaderObserved,","new(MotionTriggerId.RestFallback,"),idle),
            (trigger,idle.replace("MotionTriggerId.IdleBreeze","MotionTriggerId.IdleBlink")),
        ):
            try:
                verify(s,i)
            except ValueError:
                continue
            raise AssertionError("changed inventory accepted")
        print("PASS: fixed independent trigger inventory and negative controls")
    else:
        print(json.dumps(result,indent=2))


if __name__=="__main__":
    main()
