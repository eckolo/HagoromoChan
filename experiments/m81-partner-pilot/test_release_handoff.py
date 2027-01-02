"""Synthetic stage handoff; no provider calls or deployment."""
import copy
import unittest
import bootstrap_policy as p
import release_authority as r
import release_handoff as h
from test_release_authority import S,A,B

NOW=S["start"]+100
STACK_ID=f"arn:aws:cloudformation:{p.REGION}:{S['account']}:stack/{S['stack']}/12345678-1234-1234-1234-123456789abc"
PHASE=r.phases(S,B)[0]
CHANGE_ID=f"arn:aws:cloudformation:{p.REGION}:{S['account']}:changeSet/{PHASE}/23456789-2345-2345-2345-23456789abcd"

def observation():
    return {"scope_hash":r.canonical_hash(S),"previous_hash":r.canonical_hash(A),"candidate_hash":r.canonical_hash(B),
            "stack_id":STACK_ID,"stack_status":"UPDATE_COMPLETE",
            "current_stack_role":p.names(r.binding(S,A))["cfrole"],
            "initial_operator_grants_revoked":True,"initial_role_write_authority_frozen":True,
            "rotation_role_trust_boundary_verified":True,"rollback_read_binding_verified":True,
            "endpoint_closed":True,"dispatch_disabled":True,"no_inflight":True,"sentinel_preserved":True,
            "no_unknown_operations":True,"no_unreviewed_changesets":True,"template_shape_verified":True,
            "closed_parameters_verified":True,"reviewed_change_set_id":CHANGE_ID,"reviewed_change_set_name":PHASE,
            "create_request_role_arn":r.rotation_role_arn(S),
            "create_request_template_url":p.names(r.binding(S,B))["tplurl"],
            "change_set_status":"CREATE_COMPLETE","change_set_execution_status":"AVAILABLE",
            "change_set_changes":[{"logical_id":i,"resource_type":"AWS::Lambda::Function","action":"Modify",
                "replacement":"False","property_names":["Code"],"details_complete":True}
                                  for i in ("DotFunction","BotFunction")]}

def after():
    return {"stack_id":STACK_ID,"stack_status":"UPDATE_COMPLETE","stack_role":r.rotation_role_arn(S),
            "scope_hash":r.canonical_hash(S),"candidate_hash":r.canonical_hash(B),"change_set_id":CHANGE_ID,
            "initial_grants_still_revoked":True,"initial_role_still_frozen":True,"endpoint_closed":True,
            "dispatch_disabled":True,"no_inflight":True,"sentinel_preserved":True,"no_unknown_operations":True,
            "no_unreviewed_changesets":True,"exact_applied_artifacts_verified":True,"rotation_role_and_immutable_boundary_verified":True}

class HandoffTests(unittest.TestCase):
    def plan(self,o=None,now=NOW):
        return h.plan_first_handoff(S,A,B,observation() if o is None else o,now=now)
    def test_independent_stage_return_no_apply(self):
        o=observation();b=copy.deepcopy(o);x=self.plan(o)
        self.assertEqual(o,b)
        self.assertFalse(x["aws_action_authorized"])
        self.assertTrue(x["preserve_previous_read_binding"])
        self.assertFalse(x["automatic_rollback_instruction"])
        self.assertEqual(r.rotation_role_arn(S),x["expected_rotation_role"])
        self.assertEqual(CHANGE_ID,x["expected_change_set_id"])
        self.assertEqual(len(h.STAGES),len(set(h.STAGES)))
        self.assertNotEqual(o["current_stack_role"],x["expected_rotation_role"])
        self.assertEqual(1,len(r.phases(S,B)))
        self.assertTrue(PHASE.endswith("-code"))
    def test_unknown_and_missing_stage_evidence(self):
        original=observation()
        for k,v in original.items():
            if type(v) is bool:
                for invalid in (False,None,1,"true"):
                    with self.subTest(key=k,value=invalid),self.assertRaises(ValueError):
                        self.plan({**original,k:invalid})
            else:
                o=copy.deepcopy(original);del o[k]
                with self.subTest(key=k),self.assertRaises(ValueError): self.plan(o)
    def test_role_scope_deadline_change_set_mismatch(self):
        for k,v in [
            ("stack_id",STACK_ID.replace(S["stack"],"other")),
            ("current_stack_role",r.rotation_role_arn(S)),
            ("create_request_role_arn",p.names(r.binding(S,A))["cfrole"]),
            ("create_request_template_url",p.names(r.binding(S,A))["tplurl"]),
            ("change_set_status","FAILED"),("change_set_execution_status","UNAVAILABLE"),
            ("reviewed_change_set_id",CHANGE_ID.replace(PHASE,"other")),
            ("reviewed_change_set_name",r.phases(S,A)[0]),("scope_hash","0"*64),
            ("stack_status","UPDATE_IN_PROGRESS")]:
            with self.subTest(k=k),self.assertRaises(ValueError):self.plan({**observation(),k:v})
        for now in (S["start"]-1,S["end"],True):
            with self.subTest(now=now),self.assertRaises(ValueError):self.plan(now=now)
    def test_outside_code_diff_rejected(self):
        for k,v in [("logical_id","DotRole"),("resource_type","AWS::IAM::Role"),("action","Add"),
                    ("replacement","Conditional"),("property_names",["Code","Environment"]),
                    ("details_complete",False)]:
            o=observation();o["change_set_changes"][0][k]=v
            with self.subTest(k=k,v=v),self.assertRaises(ValueError):self.plan(o)
        o=observation();o["change_set_changes"].append(o["change_set_changes"][0])
        with self.assertRaises(ValueError):self.plan(o)
        o=observation();o["change_set_changes"][1]["logical_id"]="DotFunction"
        with self.assertRaises(ValueError):self.plan(o)
    def test_settlement_only_after_role_and_artifact_exact(self):
        x=self.plan();o=after()
        settled=h.post_handoff(S,B,x,o,now=NOW)
        self.assertEqual("offline_settlement_review_only",settled["state"])
        self.assertFalse(settled["aws_action_authorized"])
        self.assertFalse(settled["automatic_delete"])
        self.assertFalse(settled["automatic_reopen"])
        self.assertEqual(r.render_release(S,B),settled["settled_new_only_policies"])
        for k,v in [("stack_role",p.names(r.binding(S,A))["cfrole"]),("stack_status","UPDATE_ROLLBACK_COMPLETE"),
                    ("exact_applied_artifacts_verified",False),("endpoint_closed",None),
                    ("initial_role_still_frozen",False),("change_set_id","other"),("candidate_hash","0"*64)]:
            with self.subTest(key=k),self.assertRaises(ValueError):
                h.post_handoff(S,B,x,{**o,k:v},now=NOW)
    def test_same_role_not_authorized_or_context_changed(self):
        x=self.plan()
        for plan in ({**x,"aws_action_authorized":True},{**x,"expected_rotation_role":p.names(r.binding(S,A))["cfrole"]},
                     {**x,"scope_hash":"b"*64}):
            with self.assertRaises(ValueError):h.post_handoff(S,B,plan,after(),now=NOW)

if __name__=="__main__":unittest.main()
