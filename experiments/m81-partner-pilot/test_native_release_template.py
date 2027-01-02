"""Exact code-only template adapter tests with actual fixed template + fake S3."""
import copy
import json
import unittest
from pathlib import Path
from dataclasses import replace

import native_ci as ci
import native_registrar as r
import native_release_template as t
import bootstrap_policy as pilot
import release_authority as rel
import test_native_registrar as f
import test_release_authority as a

NOW=a.S["start"]+100
OLD_ZIP=b"previous package fixture"

class TemplateTests(unittest.TestCase):
    def setUp(self):
        x=f.RegistrarTests();x.setUp()
        self.source=Path(__file__).with_name("template.json").read_bytes()
        hashes=dict(x.review.source_sha256);hashes["template.json"]=ci.sha256(self.source)
        self.review=replace(x.review,source_sha256=hashes)
        self.scope={**a.S,"bucket":f.RELEASE}
        self.previous={**a.A,"git_commit":"c"*40,"zip_sha256":ci.sha256(OLD_ZIP),"zip_version":"oldz"}
        raw=t.content(pilot.render_template(json.loads(self.source),rel.binding(self.scope,self.previous)))
        self.previous.update(template_sha256=ci.sha256(raw),template_version="oldt")
        self.previous_raw=raw
        self.names=pilot.names(rel.binding(self.scope,self.previous))
        self.registration={"state":"registered_artifact_only","deployment_authorized":False,
            "requires_template_and_separate_release_review":True,"review_hash":self.review.review_hash,
            "git_commit":self.review.git_commit,"zip_sha256":self.review.artifact_sha256,
            "artifact_sha256":self.review.artifact_sha256,"release_bucket":self.review.release_bucket,
            "release_key":"assistant-bridge/"+self.review.artifact_sha256+".zip","zip_version":"newz"}
        self.s3=f.S3(b"source",b"candidate")
        self.s3.objects[(f.RELEASE,self.names["zipkey"])]=[("oldz",OLD_ZIP)]
        self.s3.objects[(f.RELEASE,self.names["tplkey"])]=[("oldt",raw)]
        self.s3.objects[(f.RELEASE,self.registration["release_key"])]=[("newz",f.ZIP_BYTES)]
    def prepare(self):
        return t.prepare(self.s3,self.scope,self.previous,self.review,self.registration,self.source,now=NOW)
    def register(self):
        raw,plan=self.prepare()
        return t.register_once(self.s3,self.scope,self.previous,self.review,self.registration,self.source,
                               now=NOW,approved_plan_hash=rel.canonical_hash(plan))
    def reject(self):
        with self.assertRaises(ValueError):self.register()
        self.assertFalse(self.s3.puts)
    def test_read_only_prepare_then_exact_template_registration(self):
        raw,plan=self.prepare()
        self.assertFalse(self.s3.puts)
        self.assertFalse(plan["aws_action_authorized"])
        new=json.loads(raw);old=json.loads(self.previous_raw)
        t.only_code_bindings(old,new)
        self.assertEqual(["assistant-bridge/"+self.review.artifact_sha256+".zip"],new["Parameters"]["ArtifactKey"]["AllowedValues"])
        self.assertEqual(["newz"],new["Parameters"]["ArtifactVersion"]["AllowedValues"])
        x=self.register()
        self.assertEqual(1,len(self.s3.puts))
        self.assertEqual("application/json",self.s3.puts[0]["ContentType"])
        self.assertEqual(plan["template_key"],self.s3.puts[0]["Key"])
        self.assertEqual("rv",x["candidate"]["template_version"])
        self.assertFalse(x["aws_action_authorized"])
        self.assertTrue(x["requires_separate_changeset_review_and_approval"])
        self.assertEqual(x["release_hash"],rel.canonical_hash(x["candidate"]))
        rel.binding(self.scope,x["candidate"])
    def test_wrong_registration(self):
        for field,value in (("review_hash","1"*64),("git_commit","c"*40),("zip_version","null"),
                            ("release_bucket",f.BUCKET),("deployment_authorized",True)):
            old=self.registration[field];self.registration[field]=value
            self.reject();self.registration[field]=old
    def test_independent_source_digest(self):
        self.source+=b" "
        self.reject()
    def test_structural_change_even_with_reviewed_new_source(self):
        # A new source digest is not enough to authorize a changed structure.
        s=json.loads(self.source);s["Resources"]["DotFunction"]["Properties"]["Timeout"]+=1
        self.source=t.content(s)
        sh=dict(self.review.source_sha256);sh["template.json"]=ci.sha256(self.source)
        self.review=replace(self.review,source_sha256=sh)
        self.registration["review_hash"]=self.review.review_hash
        self.reject()
    def test_extra_artifact_parameter_reference_rejects(self):
        s=json.loads(self.source)
        s["Outputs"]={"Unexpected":{"Value":{"Fn::Sub":"${ArtifactKey}"}}}
        with self.assertRaisesRegex(ValueError,"artifact_parameter_use_outside"):
            t.code_template_shape(s)
    def test_changed_code_shape_rejects(self):
        s=json.loads(self.source);s["Resources"]["DotFunction"]["Properties"]["Code"]={"S3Bucket":"other"}
        with self.assertRaisesRegex(ValueError,"exact_function_code_shape"):
            t.code_template_shape(s)
    def test_compare_all_structure(self):
        old=json.loads(self.previous_raw);new=copy.deepcopy(old)
        new["Resources"]["BotFunction"]["Properties"]["Timeout"]+=1
        with self.assertRaisesRegex(ValueError,"structural_IaC_change"):
            t.only_code_bindings(old,new)
    def test_previous_template_byte_drift(self):
        self.s3.objects[(f.RELEASE,self.names["tplkey"])]=[("oldt",self.previous_raw+b" ")]
        self.reject()
    def test_previous_rollback_zip_digest_drift(self):
        self.s3.objects[(f.RELEASE,self.names["zipkey"])]=[("oldz",b"changed")]
        self.reject()
    def test_candidate_zip_digest_drift(self):
        self.s3.objects[(f.RELEASE,self.registration["release_key"])]=[("newz",b"changed")]
        self.reject()
    def test_source_version_conflict(self):
        self.s3.objects[(f.RELEASE,self.registration["release_key"])].append(("other",f.ZIP_BYTES))
        self.reject()
    def test_no_approval_or_scope_mismatch(self):
        with self.assertRaisesRegex(ValueError,"template_plan_not_approved"):
            t.register_once(self.s3,self.scope,self.previous,self.review,self.registration,self.source,now=NOW,approved_plan_hash="0"*64)
        with self.assertRaisesRegex(ValueError,"outside_pilot"):
            t.prepare(self.s3,self.scope,self.previous,self.review,self.registration,self.source,now=self.scope["end"])
        self.assertFalse(self.s3.puts)
    def test_existing_template_key_not_overwritten(self):
        raw,plan=self.prepare()
        self.s3.objects[(f.RELEASE,plan["template_key"])]=[("existing",raw)]
        self.reject()
    def test_unknown_write_no_retry(self):
        self.s3.uncertain=True
        with self.assertRaises(TimeoutError):self.register()
        self.assertEqual(1,len(self.s3.puts))
        with self.assertRaisesRegex(ValueError,"template_key_already_has_history"):self.register()
        self.assertEqual(1,len(self.s3.puts))
    def test_bad_write_version(self):
        self.s3.invalid_return=True
        with self.assertRaisesRegex(ValueError,"template_registration_result_unknown"):self.register()
        self.assertEqual(1,len(self.s3.puts))
    def test_after_put_readback_mismatch(self):
        original=self.s3.get_object
        def get(**kw):
            result=original(**kw)
            if self.s3.puts and kw["VersionId"]=="rv":
                import io
                result["Body"]=io.BytesIO(b"!"*result["ContentLength"])
            return result
        self.s3.get_object=get
        with self.assertRaisesRegex(ValueError,"artifact_readback_digest"):self.register()
        self.assertEqual(1,len(self.s3.puts))
    def test_no_code_change_not_a_release(self):
        self.previous["zip_sha256"]=self.review.artifact_sha256
        with self.assertRaisesRegex(ValueError,"unchanged_code_no_update"):self.prepare()
        self.assertFalse(self.s3.puts)

if __name__=="__main__":unittest.main()
