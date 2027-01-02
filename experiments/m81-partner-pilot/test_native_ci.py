import hashlib
import base64
import io
import zipfile
import json
import tempfile
import unittest
from pathlib import Path
import native_ci as n

SHA = "a" * 40
ENV = {
    "M81_EXPECTED_COMMIT": SHA, "M81_SOURCE_COMMIT": SHA,
    "CODEBUILD_RESOLVED_SOURCE_VERSION": SHA,
    "M81_SOURCE_REPOSITORY": n.REPOSITORY,
    "M81_PIPELINE_EXECUTION_ID": "12345678-1234-1234-1234-123456789abc",
}
class CandidateTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.source = self.root / "source"
        self.source.mkdir()
        self.deps = self.root / "deps"
        self.deps.mkdir()
        self.output = self.root / "output"
        for name in n.FILES:
            (self.source / name).write_text(name, encoding="utf-8")
    def fake(self, source, output, deps):
        output.mkdir()
        p = output / "artifact.zip"
        b = b"synthetic candidate only"
        p.write_bytes(b)
        return p, hashlib.sha256(b).hexdigest()
    def test_valid_correlation(self):
        self.assertEqual(n.identity(ENV)["git_commit"], SHA)
    def test_wrong_source(self):
        for key in ("M81_EXPECTED_COMMIT", "M81_SOURCE_COMMIT", "CODEBUILD_RESOLVED_SOURCE_VERSION"):
            e = dict(ENV); e[key] = "b" * 40
            with self.assertRaises(ValueError): n.identity(e)
    def test_bad_commit(self):
        for val in ("UNSET", "latest", "a"*39, "A"*40, "", None):
            with self.assertRaises(ValueError): n.identity({**ENV,"M81_EXPECTED_COMMIT":val})
    def test_wrong_repo(self):
        with self.assertRaises(ValueError): n.identity({**ENV,"M81_SOURCE_REPOSITORY":"other/repo"})
    def test_no_exec_id(self):
        for val in ("", "not-uuid", "00000000-0000-0000-0000-000000000000"):
            with self.assertRaises(ValueError): n.identity({**ENV,"M81_PIPELINE_EXECUTION_ID":val})
    def test_candidate(self):
        m=n.build_candidate(self.source,self.deps,self.output,ENV,self.fake)
        self.assertEqual(m["state"],"build_candidate_only")
        self.assertFalse(m["aws_action_authorized"])
        self.assertEqual(set(p.name for p in self.output.iterdir()),{"candidate.zip","candidate.json"})
        self.assertEqual(m,json.loads((self.output/"candidate.json").read_text()))
        self.assertEqual(m["artifact"]["sha256"], n.sha256((self.output/"candidate.zip").read_bytes()))
    def test_not_overwrite(self):
        self.output.mkdir()
        with self.assertRaises(ValueError): n.build_candidate(self.source,self.deps,self.output,ENV,self.fake)
    def test_no_build_on_wrong_revision(self):
        def forbidden(*args): self.fail("builder called")
        with self.assertRaises(ValueError):
            n.build_candidate(self.source,self.deps,self.output,{**ENV,"M81_EXPECTED_COMMIT":"b"*40},forbidden)
        self.assertFalse(self.output.exists())
    def test_source_symlink(self):
        p=self.source/"ledger.py";p.unlink();p.symlink_to(self.source/"receiver.py")
        with self.assertRaises(ValueError): n.source_inventory(self.source)
    def test_differing_build(self):
        def drift(source,output,deps):
            p,_=self.fake(source,output,deps)
            if output.name=="second":p.write_bytes(b"different")
            return p,n.sha256(p.read_bytes())
        with self.assertRaises(ValueError): n.build_candidate(self.source,self.deps,self.output,ENV,drift)
        self.assertFalse(self.output.exists())
    def test_source_mutation(self):
        def mutate(source,output,deps):
            p,d=self.fake(source,output,deps)
            (source/"ledger.py").write_bytes(b"mutated")
            return p,d
        with self.assertRaises(ValueError): n.build_candidate(self.source,self.deps,self.output,ENV,mutate)
        self.assertFalse(self.output.exists())
    def test_reported_digest_lie(self):
        def lie(source,output,deps):
            p,_=self.fake(source,output,deps)
            return p,"0"*64
        with self.assertRaises(ValueError): n.build_candidate(self.source,self.deps,self.output,ENV,lie)
        self.assertFalse(self.output.exists())

    def test_registrar_compare(self):
        m=n.build_candidate(self.source,self.deps,self.output,ENV,self.fake)
        b=(self.output/"candidate.zip").read_bytes()
        r=n.verify_candidate(m,b,n.identity(ENV),n.source_inventory(self.source),n.sha256(b))
        self.assertFalse(r["aws_action_authorized"])
        self.assertEqual(r["state"],"candidate_bytes_verified")
    def test_registrar_rejects_id_or_byte_or_unsafe_status(self):
        m=n.build_candidate(self.source,self.deps,self.output,ENV,self.fake)
        b=(self.output/"candidate.zip").read_bytes()
        expected=n.identity(ENV)
        source=n.source_inventory(self.source)
        digest=n.sha256(b)
        for bad in ({**m,"git_commit":"b"*40},{**m,"aws_action_authorized":True},
                    {**m,"source_sha256":{**source,"ledger.py":"1"*64}},
                    {**m,"artifact":{**m["artifact"],"bytes":len(b)+1}}):
            with self.assertRaises(ValueError):
                n.verify_candidate(bad,b,expected,source,digest)
        with self.assertRaises(ValueError): n.verify_candidate(m,b+b"x",expected,source,digest)
        with self.assertRaises(ValueError): n.verify_candidate(m,b,expected,source,"2"*64)

class CanonicalTests(unittest.TestCase):
    def fixture(self, entrypoint: str, missing_runtime=False, corrupt_hash=False):
        original = io.BytesIO()
        b=b"runtime-content"
        digest=base64.urlsafe_b64encode(hashlib.sha256(b).digest()).decode().rstrip("=")
        record="example.dist-info/RECORD"
        rows=(f"../../bin/example,sha256={entrypoint},123\n"
              f"example.py,sha256={'0'*64 if corrupt_hash else digest},{len(b)}\n"
              f"{record},,\n")
        with zipfile.ZipFile(original,"w") as z:
            if not missing_runtime:z.writestr("example.py",b)
            z.writestr(record,rows)
        return original.getvalue()
    def test_ignored_entrypoint_metadata_not_change_result(self):
        a=n.canonical_archive(self.fixture("first-path"))
        b=n.canonical_archive(self.fixture("second-path"))
        self.assertEqual(a,b)
        with zipfile.ZipFile(io.BytesIO(a)) as z:
            self.assertEqual(z.read("example.py"),b"runtime-content")
            self.assertNotIn(b"../../bin", z.read("example.dist-info/RECORD"))
            self.assertTrue(all(x.compress_type==zipfile.ZIP_STORED for x in z.infolist()))
    def test_missing_runtime_is_rejected(self):
        with self.assertRaises(ValueError): n.canonical_archive(self.fixture("entry",missing_runtime=True))
    def test_runtime_hash_mismatch_is_rejected(self):
        with self.assertRaises(ValueError): n.canonical_archive(self.fixture("entry",corrupt_hash=True))

class TemplateTests(unittest.TestCase):
    def test_no_deploy_or_webhook(self):
        t=json.loads((Path(__file__).resolve().parent/"native-ci-template.json").read_text())
        r=t["Resources"];self.assertEqual(set(r),{"Build","Pipeline"})
        self.assertEqual(r["Build"]["Type"],"AWS::CodeBuild::Project")
        self.assertEqual(r["Pipeline"]["Type"],"AWS::CodePipeline::Pipeline")
        b=r["Build"]["Properties"];p=r["Pipeline"]["Properties"]
        self.assertEqual([stage["Name"] for stage in p["Stages"]],["Source","BuildOnly"])
        self.assertNotIn("Triggers",p);self.assertFalse(p["RestartExecutionOnUpdate"])
        self.assertEqual(p["ExecutionMode"],"QUEUED")
        self.assertEqual(p["Variables"][0]["DefaultValue"],"UNSET")
        source=p["Stages"][0]["Actions"][0]["Configuration"]
        self.assertEqual(source["DetectChanges"],"false")
        self.assertEqual(source["FullRepositoryId"],n.REPOSITORY)
        self.assertEqual(source["OutputArtifactFormat"],"CODE_ZIP")
        self.assertEqual(b["Source"]["Type"],"CODEPIPELINE")
        self.assertFalse(b["Environment"]["PrivilegedMode"])
        self.assertEqual(b["ConcurrentBuildLimit"],1)
        self.assertEqual(b["TimeoutInMinutes"],10)
        self.assertNotIn("Triggers",b)
        buildspec=json.loads(b["Source"]["BuildSpec"])
        self.assertEqual(buildspec["artifacts"]["files"],["candidate.json","candidate.zip"])
        block=json.dumps(buildspec)
        self.assertNotIn("aws cloudformation",block)
        self.assertNotIn("aws s3",block)
        self.assertIn("native_ci.py check-source",block)
        self.assertIn("native_ci.py build",block)

class PermissionTests(unittest.TestCase):
    def test_policy_scope_and_sizes(self):
        import native_ci_permissions as p
        a=p.render("123456789012","assistant-bridge-ci-123456789a","01234567-0123-0123-0123-0123456789ab","codeconnections")
        self.assertFalse(a["aws_action_authorized"])
        for role in ("pipeline","build"):
            q=a[role]
            for st in q["policy"]["Statement"]:
                self.assertNotIn("*",st["Action"])
                self.assertNotEqual(st["Resource"],"*")
                for action in st["Action"]:
                    self.assertFalse(action.startswith(("iam:","lambda:","cloudformation:","apigateway:","ssm:","secretsmanager:","sts:")))
            self.assertTrue(any(x["Effect"]=="Deny" and "NotAction" in x for x in q["boundary"]["Statement"]))
            self.assertLessEqual(len(json.dumps(q["boundary"],separators=(",",":"))),6144)
        self.assertEqual([x["Action"] for x in a["build"]["policy"]["Statement"] if any("UseConnection" in y for y in x["Action"])],[])
        self.assertEqual(a["pipeline"]["trust"]["Statement"][0]["Condition"]["ArnEquals"]["aws:SourceArn"],"arn:aws:codepipeline:ap-northeast-1:123456789012:assistant-bridge-ci-123456789a")
    def test_wrong_scope(self):
        import native_ci_permissions as p
        for a,nm,c,px in [("123","assistant-bridge-ci-123456789a","01234567-0123-0123-0123-0123456789ab","codeconnections"),
                         ("123456789012","other","01234567-0123-0123-0123-0123456789ab","codeconnections"),
                         ("123456789012","assistant-bridge-ci-123456789a","*","codeconnections")]:
            with self.assertRaises(ValueError):p.render(a,nm,c,px)

if __name__ == "__main__":
    unittest.main()
