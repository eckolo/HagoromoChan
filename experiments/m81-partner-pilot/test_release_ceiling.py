"""Offline shape/size and negative-scope checks, not AWS IAM simulation."""
from __future__ import annotations
import copy
import hashlib
import json
import unittest
from pathlib import Path
from unittest.mock import patch

import release_ceiling as c
import release_authority as r
import bootstrap_policy as p
from test_release_authority import S,A,B,strings,matches

ROOT=Path(__file__).resolve().parent
SOURCE=json.loads((ROOT/"template.json").read_text())
BOUND=json.loads((ROOT/"iam-boundaries.json").read_text())

def ctx():
    return {"aws:CurrentTime":p.iso(S["start"]+30),"aws:MultiFactorAuthPresent":"true",
            "aws:RequestedRegion":"ap-northeast-1","s3:ResourceAccount":S["account"]}

def cond(conditions,context):
    for op,d in conditions.items():
        for k,v in d.items():
            a=context.get(k)
            if op=="Null": ok=(a is None)==(v=="true")
            elif op in ("StringEquals","Bool"): ok=a in strings(v)
            elif op=="StringLike": ok=a is not None and matches(v,a)
            elif op=="StringNotEqualsIfExists": ok=a not in strings(v)
            elif op=="StringNotLikeIfExists": ok=a is None or not matches(v,a)
            elif op=="BoolIfExists": ok=a is None or a==v
            elif op=="DateLessThan": ok=a is not None and a<v
            elif op=="DateGreaterThanEquals": ok=a is not None and a>=v
            else: raise AssertionError(op)
            if not ok:return False
    return True

def fixture(doc,action,resource,context,external_allow=False):
    allow=external_allow
    for s in doc["Statement"]:
        a=matches(s["Action"],action) if "Action" in s else not matches(s["NotAction"],action)
        b=matches(s["Resource"],resource) if "Resource" in s else not matches(s["NotResource"],resource)
        if a and b and cond(s.get("Condition",{}),context):
            if s["Effect"]=="Deny":return False
            allow=True
    return allow

def canonical_template(scope,release):
    b=r.binding(scope,release)
    raw=(json.dumps(p.render_template(SOURCE,b),sort_keys=True,separators=(",",":"))+"\n").encode()
    return {**release,"template_sha256":hashlib.sha256(raw).hexdigest()},raw

class CeilingTests(unittest.TestCase):
    def setUp(self):
        self.c=c.narrow_rotation_ceilings(S,B)
        self.op=self.c["operator"];self.cf=self.c["deployment"]
        self.n=p.names(r.binding(S,B))
    def test_existing_full_not_installable(self):
        a=c.full_scope_assessment(S,A,BOUND)
        self.assertEqual(51,a["legacy_action_count"])
        self.assertGreater(a["identity_union_chars"],6144)
        self.assertGreater(a["action_resource_guard_chars"],6144)
        self.assertFalse(a["aws_action_authorized"])
        self.assertIn("resource_policy_source_arn_not_an_AddPermission_condition",a["blockers"])
    def test_ceiling_size_and_version_independence(self):
        self.assertLessEqual(c.policy_size(self.cf),6144)
        self.assertLessEqual(c.policy_size(self.op),6144)
        self.assertEqual(self.c,c.narrow_rotation_ceilings(S,A))
        self.assertIs(self.c["aws_action_authorized"],False)
    def test_oversize_fails_closed(self):
        with patch.object(r,"LIMIT",1000),self.assertRaisesRegex(ValueError,"immutable_ceiling_limit"):
            c.narrow_rotation_ceilings(S,B)
    def test_only_code_shape_and_byte_digest(self):
        a,old=canonical_template(S,A)
        b,new=canonical_template(S,B)
        out=c.code_only_template_gate(S,a,b,old,new,SOURCE)
        self.assertEqual("offline_code_only_shape_match",out["state"])
        self.assertIs(out["aws_action_authorized"],False)
        with self.assertRaisesRegex(ValueError,"template_byte_digest"):
            c.code_only_template_gate(S,a,b,old,new+b" ",SOURCE)
    def test_resource_policy_and_identity_changes_rejected(self):
        a,old=canonical_template(S,A)
        b,new=canonical_template(S,B)
        for path in [["Resources","DotRole"],["Resources","DotPostInvoke"],["Resources","ApiStage"],
                     ["Parameters","DispatchEnabled"],["Resources","DotFunction"],["Conditions"]]:
            d=json.loads(new);q=d
            for k in path[:-1]:q=q[k]
            q[path[-1]]={}
            raw=json.dumps(d).encode()
            with self.subTest(path=path),self.assertRaisesRegex(ValueError,"outside_code_only_template"):
                c.code_only_template_gate(S,a,{**b,"template_sha256":hashlib.sha256(raw).hexdigest()},old,raw,SOURCE)
    def test_wrong_artifact_binding_rejected(self):
        a,old=canonical_template(S,A);b,new=canonical_template(S,B)
        d=json.loads(new);d["Parameters"]["ArtifactVersion"]["AllowedValues"]=["wrong"]
        raw=json.dumps(d).encode()
        with self.assertRaisesRegex(ValueError,"outside_code_only_template"):
            c.code_only_template_gate(S,a,{**b,"template_sha256":hashlib.sha256(raw).hexdigest()},old,raw,SOURCE)
    def test_cfn_exact_code_scope_and_resource_policy_deny(self):
        n=self.n;d=self.cf;x=ctx()
        self.assertTrue(fixture(d,"lambda:UpdateFunctionCode",n["functions"][0],x))
        self.assertTrue(fixture(d,"s3:GetObjectVersion",n["ziparn"],x))
        for action,resource in [
              ("lambda:UpdateFunctionCode",n["functions"][0]+"-other"),
              ("lambda:UpdateFunctionConfiguration",n["functions"][0]),
              ("lambda:AddPermission",n["functions"][0]),
              ("lambda:RemovePermission",n["functions"][0]),
              ("lambda:PutResourcePolicy",n["functions"][0]),
              ("lambda:CreateFunction",n["functions"][0]),
              ("lambda:DeleteFunction",n["functions"][0]),
              ("iam:CreateRole",n["roles"]["dot"]),("iam:PutRolePolicy",n["roles"]["dot"]),
              ("iam:PassRole",n["roles"]["dot"]),("apigateway:PATCH",n["api"]),
              ("dynamodb:UpdateTable",n["table"]),("s3:PutBucketPolicy",n["bucket"]),
              ("s3:GetObject",n["ziparn"]),("s3:GetObjectVersion","arn:aws:s3:::other/artifact.zip")]:
            with self.subTest(action=action,resource=resource):
                self.assertFalse(fixture(d,action,resource,x,external_allow=True))
        self.assertFalse(fixture(d,"s3:GetObjectVersion",n["ziparn"],{**x,"s3:ResourceAccount":"999999999999"},external_allow=True))
        self.assertFalse(fixture(d,"lambda:UpdateFunctionCode",n["functions"][0],{**x,"aws:RequestedRegion":"us-east-1"},external_allow=True))
    def test_operator_role_template_phase_and_resource_scope(self):
        n=self.n;d=self.op;res=n["stack"][:-1]+"id";rotation_role=r.rotation_role_arn(S)
        x={**ctx(),"cloudformation:RoleArn":rotation_role,"cloudformation:TemplateUrl":n["tplurl"],
           "cloudformation:ChangeSetName":r.phases(S,B)[0],"iam:PassedToService":"cloudformation.amazonaws.com"}
        self.assertTrue(fixture(d,"cloudformation:CreateChangeSet",res,x))
        self.assertTrue(fixture(d,"cloudformation:ExecuteChangeSet",res,x))
        self.assertTrue(fixture(d,"iam:PassRole",rotation_role,x))
        for key,val in (("cloudformation:RoleArn","different"),("cloudformation:RoleArn",None),
                        ("cloudformation:TemplateUrl","https://s3.ap-northeast-1.amazonaws.com/other/a.json?versionId=x"),
                        ("cloudformation:TemplateUrl",None),("cloudformation:ChangeSetName","other"),
                        ("cloudformation:ChangeSetName",None),("aws:RequestedRegion","us-east-1"),
                        ("aws:MultiFactorAuthPresent",None),("aws:CurrentTime",p.iso(S["end"]))):
            with self.subTest(key=key,value=val):
                self.assertFalse(fixture(d,"cloudformation:CreateChangeSet",res,{**x,key:val},external_allow=True))
        self.assertFalse(fixture(d,"cloudformation:CreateChangeSet",res.replace(S["stack"],"another"),x,external_allow=True))
        self.assertFalse(fixture(d,"iam:PassRole",n["roles"]["dot"],x,external_allow=True))
        self.assertFalse(fixture(d,"iam:PassRole",n["cfrole"],x,external_allow=True))
        self.assertFalse(fixture(d,"cloudformation:CreateChangeSet",res,{**x,"cloudformation:RoleArn":n["cfrole"]},external_allow=True))
        self.assertFalse(fixture(d,"iam:PassRole",rotation_role,{**x,"iam:PassedToService":"lambda.amazonaws.com"},external_allow=True))
        for action,resource in [("iam:CreatePolicyVersion",n["cfrole"]),("iam:AttachRolePolicy",n["cfrole"]),
                                ("apigateway:PATCH",n["api"]),("cloudformation:DeleteStack",res),
                                ("lambda:UpdateFunctionCode",n["functions"][0])]:
            self.assertFalse(fixture(d,action,resource,x,external_allow=True))
    def test_future_release_identity_binding_still_required(self):
        n=self.n;d=self.op;res=n["stack"][:-1]+"id";rotation_role=r.rotation_role_arn(S)
        x={**ctx(),"cloudformation:RoleArn":rotation_role,"cloudformation:TemplateUrl":n["tplurl"],
           "cloudformation:ChangeSetName":r.phases(S,B)[0]}
        old=p.names(r.binding(S,A))
        # Deliberately demonstrate the ceiling is a namespace upper bound,
        # not a version approval. The mutable exact fragment refuses old URI.
        x["cloudformation:TemplateUrl"]=old["tplurl"]
        self.assertTrue(fixture(d,"cloudformation:CreateChangeSet",res,x))
        actual=r.render_release(S,B)["operator-release-binding"]
        self.assertFalse(fixture(actual,"cloudformation:CreateChangeSet",res,x))
    def test_max_scope_fails_closed_or_fits(self):
        long={**S,"stack":"assistant-bridge-p1-"+"x"*12,
              "bucket":"assistant-bridge-"+"y"*45,"api_id":"z"*32}
        try:
            d=c.narrow_rotation_ceilings(long,B)
        except ValueError as e:
            self.assertEqual("immutable_ceiling_limit",str(e))
        else:
            self.assertTrue(all(c.policy_size(d[k])<=6144 for k in ("operator","deployment")))

if __name__=="__main__":unittest.main()
