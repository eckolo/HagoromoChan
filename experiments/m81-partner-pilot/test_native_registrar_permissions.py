"""Contract checks and a deliberately small local policy evaluator.

This is not the AWS IAM simulator; actual service context and resource-policy
semantics remain independent deployment gates.
"""
import copy
import fnmatch
import json
import unittest
from dataclasses import replace

import native_registrar as r
import native_registrar_permissions as n
import test_native_registrar as f

START=1800000000
END=START+900
PSTART=START-300
PEND=START+86400

def ls(x):return x if type(x) is list else [x]
def matches(pattern, val):return fnmatch.fnmatchcase(val,pattern)
def applies(statement, action, resource, ctx):
    if "Action" in statement:
        if not any(matches(v,action) for v in ls(statement["Action"])):return False
    else:
        if any(matches(v,action) for v in ls(statement["NotAction"])):return False
    if "Resource" in statement:
        if not any(matches(v,resource) for v in ls(statement["Resource"])):return False
    else:
        if any(matches(v,resource) for v in ls(statement["NotResource"])):return False
    for op,pairs in statement.get("Condition",{}).items():
        for key,values in pairs.items():
            actual=ctx.get(key);vals=ls(values)
            if op=="Null":ok=(actual is None or actual==[])==(values=="true")
            elif op=="ForAllValues:StringEquals":ok=all(v in vals for v in ([] if actual is None else ls(actual)))
            elif op=="ForAnyValue:StringNotEquals":ok=any(v not in vals for v in ([] if actual is None else ls(actual)))
            elif op.endswith("IfExists") and actual is None:ok=True
            elif op=="BoolIfExists":ok=actual==values
            elif actual is None:ok=False
            elif op=="StringEquals":ok=actual in vals
            elif op=="StringNotEqualsIfExists":ok=actual not in vals
            elif op=="StringNotLikeIfExists":ok=not any(matches(v,actual) for v in vals)
            elif op=="DateLessThan":ok=actual<values
            elif op=="DateGreaterThanEquals":ok=actual>=values
            else:raise AssertionError(op)
            if not ok:return False
    return True

def effective(doc,action,resource,ctx,*,extra_grant=False):
    rows=[s for s in doc["Statement"] if applies(s,action,resource,ctx)]
    if any(s["Effect"]=="Deny" for s in rows):return False
    return extra_grant or any(s["Effect"]=="Allow" for s in rows)

class ScopeTests(unittest.TestCase):
    def setUp(self):
        x=f.RegistrarTests();x.setUp();self.review=x.review
        self.obs=r.provider_observation(x.cp,x.cp,self.review)
        self.result=self.render()
        self.policy=self.result["policy"];self.boundary=self.result["boundary"]
        self.n=self.result["scope"]
        self.ctx={"aws:RequestedRegion":r.REGION,"aws:CurrentTime":n.timestamp(START+1),
                  "s3:ResourceAccount":self.review.account,"aws:SecureTransport":"true"}
    def render(self,review=None,obs=None,**kw):
        args=dict(start=START,end=END,pilot_start=PSTART,pilot_end=PEND,now=START+1);args.update(kw)
        return n.render(review or self.review,obs or self.obs,**args)
    def ok(self,action,resource,ctx=None):
        c=self.ctx if ctx is None else ctx
        return all(effective(p,action,resource,c,extra_grant=True) for p in (self.policy,self.boundary))
    def denied(self,action,resource,ctx=None):
        self.assertFalse(self.ok(action,resource,ctx),(action,resource,ctx))
    def test_all_required_actions(self):
        self.assertTrue(self.ok("codepipeline:GetPipelineExecution",self.n["pipeline"]))
        self.assertTrue(self.ok("codepipeline:ListActionExecutions",self.n["pipeline"]))
        self.assertTrue(self.ok("codebuild:BatchGetBuilds",self.n["project"]))
        self.assertTrue(self.ok("s3:GetBucketVersioning",self.n["ci_bucket"]))
        self.assertTrue(self.ok("s3:ListBucketVersions",self.n["ci_bucket"],dict(self.ctx,**{"s3:prefix":self.obs["source_key"]})))
        self.assertTrue(self.ok("s3:GetObjectVersion",self.n["source"],dict(self.ctx,**{"s3:versionid":self.review.source_version})))
        self.assertTrue(self.ok("s3:GetObjectVersion",self.n["candidate"],dict(self.ctx,**{"s3:versionid":self.review.candidate_version})))
        self.assertTrue(self.ok("s3:PutObject",self.n["release"],dict(self.ctx,**{"s3:if-none-match":"*"})))
        self.assertTrue(self.ok("s3:GetObjectVersion",self.n["release"],dict(self.ctx,**{"s3:versionid":"new-verified-version"})))
    def test_no_start_deploy_or_iam_even_if_granted(self):
        for a in ["codepipeline:StartPipelineExecution","codebuild:StartBuild","iam:PassRole","iam:CreatePolicyVersion",
                  "cloudformation:ExecuteChangeSet","lambda:UpdateFunctionCode","sts:AssumeRole","s3:DeleteObject",
                  "s3:DeleteObjectVersion","s3:PutBucketVersioning","s3:GetObject","s3:PutObjectAcl"]:
            self.denied(a,self.n["release"])
    def test_exact_pipeline_and_project(self):
        self.denied("codepipeline:GetPipelineExecution",self.n["pipeline"]+"-other")
        self.denied("codebuild:BatchGetBuilds",self.n["project"]+"-other")
    def test_exact_versions_and_keys(self):
        for ctx in (self.ctx,dict(self.ctx,**{"s3:versionid":"wrong"})):
            self.denied("s3:GetObjectVersion",self.n["source"],ctx)
            self.denied("s3:GetObjectVersion",self.n["candidate"],ctx)
        self.denied("s3:GetObjectVersion",self.n["source"]+"other",dict(self.ctx,**{"s3:versionid":self.review.source_version}))
        self.denied("s3:GetObjectVersion",self.n["release"]+"other")
    def test_exact_prefix_for_list(self):
        for c in (self.ctx,dict(self.ctx,**{"s3:prefix":self.review.pipeline+"/"})):
            self.denied("s3:ListBucketVersions",self.n["ci_bucket"],c)
            self.denied("s3:ListBucketVersions",self.n["release_bucket"],c)
    def test_write_only_create_exact_key(self):
        for c in (self.ctx,dict(self.ctx,**{"s3:if-none-match":"x"}),dict(self.ctx,**{"s3:if-none-match":"*","s3:x-amz-copy-source":"bucket/key"})):
            self.denied("s3:PutObject",self.n["release"],c)
        for key in (self.n["source"],self.n["candidate"],self.n["release"]+"x"):
            self.denied("s3:PutObject",key,dict(self.ctx,**{"s3:if-none-match":"*"}))
    def test_missing_or_wrong_scope_context(self):
        for key,bad in (("aws:RequestedRegion","us-east-1"),("s3:ResourceAccount","9"*12),
                        ("aws:SecureTransport","false"),("aws:CurrentTime",n.timestamp(END))):
            c=dict(self.ctx);c[key]=bad
            self.denied("s3:PutObject",self.n["release"],dict(c,**{"s3:if-none-match":"*"}))
            del c[key]
            self.denied("s3:PutObject",self.n["release"],dict(c,**{"s3:if-none-match":"*"}))
        self.denied("codepipeline:GetPipelineExecution",self.n["pipeline"],dict(self.ctx,**{"aws:CurrentTime":n.timestamp(START-1)}))
    def test_exact_window_and_hard_pilot_expiry(self):
        for kw in (dict(end=START+901),dict(now=END),dict(start=PSTART-1),dict(pilot_end=PSTART+604801)):
            with self.assertRaises(ValueError):self.render(**kw)
        self.assertFalse(effective(self.boundary,"codepipeline:GetPipelineExecution",self.n["pipeline"],
                                   dict(self.ctx,**{"aws:CurrentTime":n.timestamp(PEND)}),extra_grant=True))
    def test_trust_excludes_ci_roles_and_is_stable(self):
        t=self.result["trust"]["Statement"][0]
        self.assertEqual(self.result["trusted_runner_arn"],t["Principal"]["AWS"])
        self.assertEqual(t["Principal"]["AWS"],t["Condition"]["ArnEquals"]["aws:PrincipalArn"])
        self.assertNotIn("codebuild.amazonaws.com",json.dumps(t))
        changed=replace(self.review,source_sha256=dict(self.review.source_sha256),artifact_sha256="b"*64,git_commit="c"*40)
        result=self.render(changed)
        self.assertEqual(self.boundary,result["boundary"])
        self.assertEqual(self.result["trust"],result["trust"])
        self.assertNotEqual(self.policy,result["policy"])
    def test_outer_boundary_denies_other_pilot_and_other_file_types(self):
        for key in (self.n["release_bucket"]+"/other.zip",
                    self.n["release_bucket"]+"/assistant-bridge/"+"a"*64+".json",
                    self.n["release_bucket"]+"-other/assistant-bridge/"+"a"*64+".zip"):
            self.assertFalse(effective(self.boundary,"s3:PutObject",key,dict(self.ctx,**{"s3:if-none-match":"*"}),extra_grant=True))
    def test_untrusted_shape_and_long_key_fail_closed(self):
        for obs in ({**self.obs,"source_key":"../bad"},{**self.obs,"candidate_key":self.obs["source_key"]},
                    {**self.obs,"build_id":"fake"},{**self.obs,"source_key":self.review.pipeline+"/"+"x"*500,"candidate_key":self.review.pipeline+"/"+"y"*500}):
            with self.assertRaises(ValueError):self.render(obs=obs)
    def test_policies_fit_iam_limit_and_no_authorization(self):
        for policy in (self.policy,self.boundary):
            self.assertLessEqual(len(json.dumps(policy,separators=(",",":"))),6144)
        self.assertFalse(self.result["aws_action_authorized"])
    def test_observer_read_metadata_only(self):
        x=n.render_observer(self.review.account,self.review.pipeline,pilot_start=PSTART,pilot_end=PEND)
        self.assertFalse(x["aws_action_authorized"])
        p=x["policy"]
        self.assertTrue(effective(p,"codepipeline:GetPipelineExecution",self.n["pipeline"],self.ctx))
        self.assertTrue(effective(p,"s3:ListBucketVersions",self.n["ci_bucket"],dict(self.ctx,**{"s3:prefix":self.obs["source_key"]})))
        for a,res in (("s3:PutObject",self.n["release"]),("s3:GetObjectVersion",self.n["source"]),("codebuild:StartBuild",self.n["project"]),
                      ("s3:ListBucketVersions",self.n["release_bucket"])):
            self.assertFalse(effective(p,a,res,self.ctx,extra_grant=True))

if __name__=="__main__":unittest.main()
