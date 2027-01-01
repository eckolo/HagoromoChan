"""Candidate only: exact synthetic regression fixtures, no external I/O."""
import copy
import json
import subprocess
import sys
import unittest

import post_core as p
import test_post_core as t
import test_run_post as cli

CUTOFF = "2026-12-30T22:30:00Z"
LATER = "2026-12-30T22:30:01Z"


def low_count():
    h=t.fixture()
    h["news"]["coverage"]["general"]["official_web"]["n_checked"]=0
    return h


def reused(axis="general"):
    h=t.fixture()
    item=copy.deepcopy(h["news"]["items"][0])
    item.update(item_id=t.ITEM2, axis=axis, title="合成記事2")
    h["news"]["items"].append(item)
    h["news"]["coverage"][axis]["outcome"]="items"
    return h


class V21Tests(unittest.TestCase):
    def assert_code(self, code, f, *args, **kwargs):
        with self.assertRaises(p.IntakeError) as caught:
            f(*args, **kwargs)
        self.assertEqual(caught.exception.code,code)

    def test_default_strict_count(self):
        self.assert_code("coverage_conflict",t.val,low_count())

    def test_opt_in_count_diagnostic_not_rejection(self):
        with p.source_policy(CUTOFF):
            v=t.val(low_count())
            d=p.source_count_diagnostics(v)
            self.assertEqual(d["validation_policy"],"v2.1")
            self.assertFalse(d["source_retrieval_proven_by_counts"])
            self.assertEqual(d["axes"]["general"]["official_web"],{
                "n_checked":0,"unique_citations":1,"citation_references":1,
                "n_checked_less_than_unique_citations":True})

    def test_same_axis_reuse_default_strict_new_ok(self):
        self.assert_code("duplicate_source",t.val,reused())
        with p.source_policy(CUTOFF):
            d=p.source_count_diagnostics(t.val(reused()))
            self.assertEqual(d["axes"]["general"]["official_web"]["unique_citations"],1)
            self.assertEqual(d["axes"]["general"]["official_web"]["citation_references"],2)

    def test_cross_axis_reuse_preserved(self):
        t.val(reused("interests"))
        with p.source_policy(CUTOFF):
            d=p.source_count_diagnostics(t.val(reused("interests")))
            self.assertEqual(d["axes"]["general"]["official_web"]["unique_citations"],1)
            self.assertEqual(d["axes"]["interests"]["official_web"]["unique_citations"],1)

    def test_duplicate_within_article_rejected(self):
        h=t.fixture()
        s=h["news"]["items"][0]["original_sources"]
        s.append(copy.deepcopy(s[0]))
        with p.source_policy(CUTOFF):
            self.assert_code("duplicate_source",t.val,h)

    def test_x_alias_within_item_rejected(self):
        h=t.fixture()
        s=h["news"]["items"][0]["original_sources"]
        s[:]=[dict(s[0],url="https://x.com/example/status/123"),
              dict(s[0],url="https://twitter.com/example/status/123")]
        with p.source_policy(CUTOFF):
            self.assert_code("duplicate_source",t.val,h)

    def test_unavailable_provider_rejected_even_with_relaxation(self):
        h=t.fixture()
        h["news"]["coverage"]["general"]["official_web"].update(status="unavailable",method="none",n_checked=0,query="")
        with p.source_policy(CUTOFF):
            self.assert_code("coverage_conflict",t.val,h)

    def test_no_source_remains_rejected(self):
        h=t.fixture()
        h["news"]["items"][0]["original_sources"]=[]
        with p.source_policy(CUTOFF):
            self.assert_code("source_missing",t.val,h)

    def test_bad_source_time_role_and_url_remain_rejected(self):
        with p.source_policy(CUTOFF):
            h=t.fixture();h["news"]["items"][0]["original_sources"][0]["published_at"]="2026-12-30T15:00:00Z"
            self.assert_code("source_time",t.val,h)
            h=t.fixture();h["news"]["items"][0]["original_sources"][0]["source_role"]="unknown"
            self.assert_code("evidence_conflict",t.val,h)
            h=t.fixture();h["news"]["items"][0]["original_sources"][0]["url"]="http://example.com/bad"
            self.assert_code("invalid_url",t.val,h)

    def test_old_issue_not_reinterpreted(self):
        with p.source_policy(LATER):
            self.assert_code("coverage_conflict",t.val,low_count(),historical=True)
            self.assert_code("duplicate_source",t.val,reused(),historical=True)

    def test_policy_restores_after_scope(self):
        with p.source_policy(CUTOFF):
            t.val(low_count())
        self.assert_code("coverage_conflict",t.val,low_count())

    def test_canonical_identity_for_valid_unchanged_issue(self):
        old=t.val()
        with p.source_policy(CUTOFF):
            new=t.val()
            self.assertEqual(old,new)
            self.assertEqual(p.identity(old),p.identity(new))

    def test_letter_unchanged(self):
        h=t.fixture("letter")
        old=t.val(h)
        with p.source_policy(CUTOFF):
            self.assertEqual(old,t.val(h))

    def run_cli(self,operation,h,flags=(),**kw):
        q={"op":operation,"role":"hagoromo","now":"2026-12-30T23:30:00Z","post":cli.post(h),**kw}
        r=subprocess.run([sys.executable,"run_post.py",*flags],input=json.dumps(q),text=True,capture_output=True)
        return r.returncode,json.loads(r.stdout)

    def test_untrusted_json_cannot_opt_in(self):
        rc,d=self.run_cli("validate",low_count(),v21_effective_at=CUTOFF)
        self.assertEqual((2,"coverage_conflict"),(rc,d["error"]))

    def test_cli_explicit_cutoff_diagnostic(self):
        rc,d=self.run_cli("source_diagnostics",low_count(),("--v21-effective-at",CUTOFF))
        self.assertEqual(rc,0,d)
        self.assertTrue(d["result"]["axes"]["general"]["official_web"]["n_checked_less_than_unique_citations"])

    def test_cli_cutoff_invalid_or_older(self):
        rc,d=self.run_cli("validate",low_count(),("--v21-effective-at","invalid"))
        self.assertEqual(rc,2,d)
        rc,d=self.run_cli("validate",low_count(),("--v21-effective-at",LATER))
        self.assertEqual((2,"coverage_conflict"),(rc,d["error"]))

    def test_cli_archive_receive_and_reconcile(self):
        h=low_count()
        flags=("--v21-effective-at",CUTOFF)
        rc,d=self.run_cli("archive_receive_record",h,flags,at="2026-12-30T23:10:00Z")
        self.assertEqual(rc,0,d);rec=d["result"]
        self.assertEqual(rec["receipt"]["digest"],p.digest_post(h,t.BODY))
        rs=cli.receipt(rec["receipt"],rec["path"],"id:v21receipt")
        for k in ("before","after"):
            rs[k]["file"]["server_modified"]="2026-12-30T23:10:01Z"
        # Exact sandbox snapshot for moved file; preserve receipt original info.
        src=cli.post(h);path=rec["receipt"]["source"]["path"]
        dstpath=path.replace("/inbox/","/received/")
        dst=copy.deepcopy(src)
        for k in ("before","after"):
            dst[k]["file"]["path_display"]=dstpath
            dst[k]["file"]["rev"]="abcdef12345678"
            dst[k]["file"]["server_modified"]="2026-12-30T23:11:00Z"
        dst["fetch"]["metadata"]["path_display"]=dstpath
        rc,d=self.run_cli("archive_plan",h,flags,archive_record=rs,destination={"path":dstpath,"state":"absent_verified"},attempt="known_none")
        self.assertEqual(rc,0,d);self.assertEqual(d["result"]["state"],"prepare_once")
        rc,d=self.run_cli("archive_reconcile",h,flags,archive_record=rs,source={"path":path,"state":"absent_verified"},destination={"path":dstpath,"state":"snapshot","snapshot":dst})
        self.assertEqual(rc,0,d);self.assertEqual(d["result"]["state"],"move_confirmed")


if __name__=="__main__":
    unittest.main()
