"""No AWS calls. Independent, deliberately small policy-shape tests."""
import copy
import fnmatch
import unittest

import release_authority as r

S={"account":"123456789012","stack":"assistant-bridge-p1-abcdefghij",
   "api_id":"abc123abcd","bucket":"assistant-bridge-abcdefghij-artifacts",
   "start":1800000000,"end":1800003600,
   "admin_arn":"arn:aws:iam::123456789012:user/admin","pool_id":"ap-northeast-1_fixture"}
A={"git_commit":"a"*40,"zip_sha256":"1"*64,"zip_version":"fixture-1",
   "template_sha256":"2"*64,"template_version":"fixture-2"}
B={"git_commit":"b"*40,"zip_sha256":"3"*64,"zip_version":"fixture-3",
   "template_sha256":"4"*64,"template_version":"fixture-4+/="}

def observations():
    docs=r.render_release(S,A)
    return {
        "scope_hash":r.canonical_hash(S),"previous_release_hash":r.canonical_hash(A),
        "candidate_release_hash":r.canonical_hash(B),
        "endpoint_closed":True,"dispatch_disabled":True,"pending_changesets_empty":True,
        "inflight_empty":True,"sentinel_preserved":True,"artifacts_readback_verified":True,
        "no_uncertain_operations":True,
        "policies":{k:{"arn":r.policy_arns(S)[k],"default":"v2",
          "versions":[{"id":"v1","default":False},{"id":"v2","default":True}],
          "default_document":v} for k,v in docs.items()}
    }

def row(policy,sid):
    return next(s for s in policy["Statement"] if s["Sid"]==sid)

# Independent fixture matcher only: exact subset emitted by this module.
# No claim to model AWS action-resource applicability, resource principals,
# case handling, service-generated keys or the full IAM evaluation engine.
def strings(v):
    return v if type(v) is list else [v]

def matches(patterns,value):
    return any(fnmatch.fnmatchcase(value,p) for p in strings(patterns))

def match_condition(c,ctx):
    for op,d in c.items():
        for k,v in d.items():
            actual=ctx.get(k)
            if op=="Null":
                passed=(actual is None)==(v=="true")
            elif op=="StringEquals" or op=="Bool":
                passed=actual in strings(v)
            elif op=="StringNotEqualsIfExists":
                passed=actual not in strings(v)
            elif op=="BoolIfExists":
                passed=actual is None or actual==v
            elif op=="DateLessThan":
                passed=actual is not None and actual<v
            elif op=="DateGreaterThanEquals":
                passed=actual is not None and actual>=v
            else:
                raise AssertionError(op)
            if not passed:
                return False
    return True

def fixture_evaluate(policy,action,resource,ctx,external_allow=False):
    allow=external_allow
    for s in policy["Statement"]:
        a=matches(s["Action"],action) if "Action" in s else not matches(s["NotAction"],action)
        b=matches(s["Resource"],resource) if "Resource" in s else not matches(s["NotResource"],resource)
        if a and b and match_condition(s.get("Condition",{}),ctx):
            if s["Effect"]=="Deny":
                return False
            allow=True
    return allow

class ReleasePlanTests(unittest.TestCase):
    def plan(self,obs=None,previous=None,candidate=None,scope=None,now=None):
        return r.plan_rotation(S if scope is None else scope,A if previous is None else previous,
            B if candidate is None else candidate,observations() if obs is None else obs,
            now=S["start"]+100 if now is None else now)
    def test_valid_is_offline_only(self):
        p=self.plan()
        self.assertEqual("offline_review_only",p["state"])
        self.assertIs(p["aws_action_authorized"],False)
        self.assertIs(p["retain_old_defaults"],True)
        self.assertIs(p["auto_delete_versions"],False)
        self.assertIs(p["auto_rollback"],False)
        self.assertEqual({"v2"},set(p["old_default_versions"].values()))
        self.assertEqual(1,len(set(p["candidate_phases"])))
        self.assertTrue(set(p["candidate_phases"]).isdisjoint(r.phases(S,A)))
        self.assertIn("immutable_operator_and_deployment_ceilings",p["remaining_gates"])
    def test_unknown_extra_and_required_fields(self):
        for key in observations():
            with self.subTest(key=key):
                o=observations();del o[key]
                with self.assertRaises(ValueError): self.plan(o)
        for key in ("account","stack","region","bucket","end","owner_role"):
            with self.subTest(key=key):
                s={**S,key:"changed"}
                with self.assertRaises(ValueError): self.plan(scope=s)
    def test_each_preflight_false_unknown_nonbool(self):
        for key in ("endpoint_closed","dispatch_disabled","pending_changesets_empty",
                    "inflight_empty","sentinel_preserved","artifacts_readback_verified","no_uncertain_operations"):
            for value in (False,None,1,"true"):
                with self.subTest(key=key,value=value):
                    o=observations();o[key]=value
                    with self.assertRaisesRegex(ValueError,key): self.plan(o)
    def test_hash_mismatch(self):
        for k in ("scope_hash","previous_release_hash","candidate_release_hash"):
            o=observations();o[k]="f"*64
            with self.subTest(key=k),self.assertRaises(ValueError): self.plan(o)
    def test_stale_or_invalid_release(self):
        for change in ({"git_commit":A["git_commit"]},{"git_commit":"main"},{"git_commit":"0"*40},
                       {"template_sha256":A["template_sha256"]},{"template_sha256":"0"*64},
                       {"zip_sha256":"0"*64},{"zip_version":"null"},{"template_version":"a?other"},
                       {"template_version":"*"},{"extra":"arbitrary"}):
            with self.subTest(change=change),self.assertRaises(ValueError):
                self.plan(candidate={**B,**change})
    def test_same_zip_new_version_rejected(self):
        with self.assertRaisesRegex(ValueError,"same_zip_different_version"):
            self.plan(candidate={**B,"zip_sha256":A["zip_sha256"]})
    def test_same_zip_same_version_valid(self):
        b={**B,"zip_sha256":A["zip_sha256"],"zip_version":A["zip_version"]}
        o=observations();o["candidate_release_hash"]=r.canonical_hash(b)
        p=self.plan(o,candidate=b)
        cf=p["candidate_policies"]["deployment-release-binding"]
        self.assertTrue(row(cf,"ReadExactZip")["Resource"].endswith("/"+"1"*64+".zip"))
        self.assertEqual("fixture-1",row(cf,"ReadExactZip")["Condition"]["StringEquals"]["s3:VersionId"])
    def test_expiry_and_early(self):
        for now in (S["start"]-1,S["end"],S["end"]+1,True):
            with self.subTest(now=now),self.assertRaisesRegex(ValueError,"outside_pilot"):
                self.plan(now=now)
    def test_full_versions_stops_without_delete(self):
        for k in r.POLICY_KEYS:
            o=observations()
            o["policies"][k]["versions"]=[{"id":f"v{i}","default":i==2} for i in range(1,6)]
            with self.subTest(k=k),self.assertRaisesRegex(ValueError,"policy_version_slots_exhausted"):
                self.plan(o)
    def test_two_deployment_slots_required_for_transition_and_settle(self):
        o=observations()
        o["policies"]["deployment-release-binding"]["versions"]=[{"id":f"v{i}","default":i==2} for i in range(1,5)]
        with self.assertRaisesRegex(ValueError,"policy_version_slots_exhausted"): self.plan(o)
        o=observations()
        o["policies"]["operator-release-binding"]["versions"]=[{"id":f"v{i}","default":i==2} for i in range(1,5)]
        self.assertEqual("offline_review_only",self.plan(o)["state"])
    def test_transition_retains_only_exact_previous_provider_inputs(self):
        plan=self.plan()
        self.assertTrue(plan["settle_requires_verified_closed_success"])
        op=plan["candidate_policies"]["operator-release-binding"]
        cf=plan["candidate_policies"]["deployment-release-binding"]
        settled=plan["settled_new_only_policies"]["deployment-release-binding"]
        self.assertEqual(r.render_release(S,B)["operator-release-binding"],op)
        self.assertEqual(4,len(cf["Statement"]))
        self.assertEqual(2,len(settled["Statement"]))
        self.assertEqual("s3:GetObjectVersion",row(cf,"RollbackOnlyReadExactZip")["Action"])
        self.assertEqual("fixture-1",row(cf,"RollbackOnlyReadExactZip")["Condition"]["StringEquals"]["s3:VersionId"])
        self.assertEqual("fixture-2",row(cf,"RollbackOnlyReadExactTemplate")["Condition"]["StringEquals"]["s3:VersionId"])
        self.assertTrue(all(v["Action"]=="s3:GetObjectVersion" for v in cf["Statement"]))
        self.assertNotIn("fixture-2",str(op))
    def test_default_mismatch_or_policy_drift(self):
        for k in r.POLICY_KEYS:
            for mut in ("arn","default","versions","default_document"):
                with self.subTest(k=k,mut=mut):
                    o=observations()
                    v=o["policies"][k]
                    if mut=="arn":v[mut]=v[mut]+"-boundary"
                    elif mut=="default":v[mut]="v1"
                    elif mut=="versions":v[mut].append({"id":"v2","default":False})
                    else:v[mut]["Statement"][0]["Resource"]="*"
                    with self.assertRaises(ValueError): self.plan(o)
    def test_render_version_and_phase_constraints(self):
        doc=r.render_release(S,B)
        op=doc["operator-release-binding"];cf=doc["deployment-release-binding"]
        c=row(op,"CreateExactReleaseChangeSet")
        self.assertEqual("arn:aws:cloudformation:ap-northeast-1:123456789012:stack/assistant-bridge-p1-abcdefghij/*",c["Resource"])
        self.assertEqual("arn:aws:iam::123456789012:role/assistant-bridge/assistant-bridge-p1-abcdefghij-deployment-rotation",c["Condition"]["StringEquals"]["cloudformation:RoleArn"])
        self.assertEqual("https://s3.ap-northeast-1.amazonaws.com/assistant-bridge-abcdefghij-artifacts/assistant-bridge/"+"4"*64+".json?versionId=fixture-4%2B%2F%3D",c["Condition"]["StringEquals"]["cloudformation:TemplateUrl"])
        self.assertEqual("fixture-4+/=",row(cf,"ReadExactTemplate")["Condition"]["StringEquals"]["s3:VersionId"])
        self.assertEqual("fixture-3",row(cf,"ReadExactZip")["Condition"]["StringEquals"]["s3:VersionId"])
        self.assertTrue(all(v["Action"]=="s3:GetObjectVersion" for v in cf["Statement"]))
        self.assertNotIn("fixture-2",str(doc))
    def test_operator_fragment_rejects_wrong_template_role_name_region_time(self):
        doc=r.render_release(S,B)["operator-release-binding"]
        row1=row(doc,"CreateExactReleaseChangeSet")
        c={"aws:CurrentTime":"2027-01-15T08:01:00Z","aws:MultiFactorAuthPresent":"true",
             "aws:RequestedRegion":"ap-northeast-1",
             "cloudformation:RoleArn":row1["Condition"]["StringEquals"]["cloudformation:RoleArn"],
             "cloudformation:TemplateUrl":row1["Condition"]["StringEquals"]["cloudformation:TemplateUrl"],
             "cloudformation:ChangeSetName":r.phases(S,B)[0]}
        # Epoch-derived timestamp avoids an implicit fixture clock.
        c["aws:CurrentTime"]=r.pilot.iso(S["start"]+100)
        res=row1["Resource"][:-1]+"fixed"
        self.assertTrue(fixture_evaluate(doc,"cloudformation:CreateChangeSet",res,c))
        for k,v in (("cloudformation:RoleArn","wrong"),("cloudformation:TemplateUrl","wrong"),
                    ("cloudformation:ChangeSetName",r.phases(S,A)[0]),
                    ("aws:RequestedRegion","us-east-1"),("aws:MultiFactorAuthPresent","false"),
                    ("aws:CurrentTime",r.pilot.iso(S["end"]))):
            with self.subTest(k=k):self.assertFalse(fixture_evaluate(doc,"cloudformation:CreateChangeSet",res,{**c,k:v}))
        self.assertFalse(fixture_evaluate(doc,"cloudformation:CreateChangeSet",res+"other/stack",{**c,"cloudformation:ChangeSetName":"other"}))
        self.assertFalse(fixture_evaluate(doc,"cloudformation:CreateChangeSet","arn:aws:cloudformation:ap-northeast-1:123456789012:stack/other/fixed",c))
    def test_approver_exact_scope_and_explicit_denies(self):
        doc=r.approver_candidate(S,B)
        arn=r.policy_arns(S)["operator-release-binding"]
        c={"aws:CurrentTime":r.pilot.iso(S["start"]+100),"aws:MultiFactorAuthPresent":"true","aws:RequestedRegion":"ap-northeast-1","s3:if-none-match":"*","s3:ResourceAccount":"123456789012"}
        self.assertTrue(fixture_evaluate(doc,"iam:CreatePolicyVersion",arn,c))
        for action,resource in [
            ("iam:CreatePolicyVersion",arn+"-boundary"),
            ("iam:SetDefaultPolicyVersion","arn:aws:iam::123456789012:policy/admin"),
            ("iam:DeletePolicyVersion",arn),("iam:AttachRolePolicy",arn),
            ("iam:PassRole","*"),("iam:UpdateAssumeRolePolicy","*"),
            ("sts:AssumeRole","*"),("cloudformation:ExecuteChangeSet","*"),
            ("lambda:AddPermission","*"),("s3:PutBucketPolicy","arn:aws:s3:::assistant-bridge-abcdefghij-artifacts"),
            ("s3:DeleteObjectVersion","arn:aws:s3:::assistant-bridge-abcdefghij-artifacts/assistant-bridge/o.zip")]:
            with self.subTest(action=action,resource=resource):
                self.assertFalse(fixture_evaluate(doc,action,resource,c,external_allow=True))
        for change in ({"aws:MultiFactorAuthPresent":"false"},{"aws:MultiFactorAuthPresent":None},
                       {"aws:CurrentTime":None},{"aws:CurrentTime":r.pilot.iso(S["end"])},
                       {"aws:CurrentTime":r.pilot.iso(S["start"]-1)}):
            self.assertFalse(fixture_evaluate(doc,"iam:CreatePolicyVersion",arn,{**c,**change},external_allow=True))
    def test_approver_artifact_conditions(self):
        doc=r.approver_candidate(S,B)
        res="arn:aws:s3:::assistant-bridge-abcdefghij-artifacts/assistant-bridge/"+"3"*64+".zip"
        c={"aws:CurrentTime":r.pilot.iso(S["start"]+100),"aws:MultiFactorAuthPresent":"true","aws:RequestedRegion":"ap-northeast-1","s3:if-none-match":"*","s3:ResourceAccount":"123456789012"}
        self.assertTrue(fixture_evaluate(doc,"s3:PutObject",res,c))
        for change in ({"s3:if-none-match":None},{"s3:if-none-match":"changed"},
                       {"s3:x-amz-copy-source":"otherbucket/otherkey"},{"aws:RequestedRegion":"us-east-1"},
                       {"aws:RequestedRegion":None},{"s3:ResourceAccount":"999999999999"},{"s3:ResourceAccount":None}):
            with self.subTest(change=change):self.assertFalse(fixture_evaluate(doc,"s3:PutObject",res,{**c,**change},external_allow=True))
        self.assertFalse(fixture_evaluate(doc,"s3:PutObject",res.replace("abcdefghij","other"),c,external_allow=True))
        self.assertFalse(fixture_evaluate(doc,"s3:PutObject",res.replace("/assistant-bridge/","/other/"),c,external_allow=True))
        self.assertFalse(fixture_evaluate(doc,"s3:GetObject",res,c,external_allow=True))
        self.assertTrue(fixture_evaluate(doc,"s3:GetObjectVersion",res,c))
    def test_exact_version_rejects_old_and_missing(self):
        doc=r.render_release(S,B)["deployment-release-binding"]
        s=row(doc,"ReadExactZip")
        c={"aws:CurrentTime":r.pilot.iso(S["start"]+100),"aws:RequestedRegion":"ap-northeast-1","s3:VersionId":"fixture-3"}
        self.assertTrue(fixture_evaluate(doc,"s3:GetObjectVersion",s["Resource"],c))
        for raw in ("fixture-1",None,"fixture-4+/="):
            self.assertFalse(fixture_evaluate(doc,"s3:GetObjectVersion",s["Resource"],{**c,"s3:VersionId":raw}))
        self.assertFalse(fixture_evaluate(doc,"s3:GetObjectVersion",s["Resource"].replace("3"*64,"1"*64),c))
        self.assertFalse(fixture_evaluate(doc,"s3:GetObject",s["Resource"],c))
    def test_approver_ceiling_unchanged_across_release(self):
        self.assertEqual(r.approver_candidate(S,A),r.approver_candidate(S,B))
    def test_no_mutation_and_deterministic(self):
        o=observations();c=copy.deepcopy(o)
        first=self.plan(o);second=self.plan(o)
        self.assertEqual(o,c);self.assertEqual(first,second)

if __name__=="__main__":
    unittest.main()
