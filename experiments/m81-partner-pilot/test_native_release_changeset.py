"""Fake provider API data, including complete resource contexts, no AWS."""
import copy
import datetime as dt
import json
import unittest

import native_release_changeset as c
import native_release_template as t
import release_authority as r
import bootstrap_policy as pilot
import test_native_release_template as f

NOW=f.NOW
SUFFIX="12345678-1111-2222-3333-123456789abc"
CID="12345678-1111-2222-3333-123456789abd"
TOKEN="12345678-1111-2222-3333-123456789abe"

class Provider:
    def __init__(self,scope,previous,candidate,old,new,first=True):
        self.sid=pilot.names(r.binding(scope,previous))["stack"][:-1]+SUFFIX
        self.phase=r.phases(scope,candidate)[0]
        self.cid=f"arn:aws:cloudformation:{pilot.REGION}:{scope['account']}:changeSet/{self.phase}/{CID}"
        self.role=pilot.names(r.binding(scope,previous))["cfrole"] if first else r.rotation_role_arn(scope)
        self.old=old;self.new=new
        prior={}
        for key,spec in old["Parameters"].items():
            if spec.get("NoEcho"):prior[key]="****"
            elif len(spec.get("AllowedValues",[]))==1:prior[key]=str(spec["AllowedValues"][0])
            elif key in ("PilotApproved","MetadataEnabled","IngressEnabled","DispatchEnabled"):prior[key]="NO"
            else:raise AssertionError(key)
        tags={"Purpose":"AssistantBridge","Feed":scope["stack"]}
        self.stack={"StackId":self.sid,"StackName":scope["stack"],"StackStatus":"UPDATE_COMPLETE",
            "RoleARN":self.role,"CreationTime":dt.datetime.fromtimestamp(scope["start"],dt.timezone.utc),
            "Parameters":[{"ParameterKey":k,"ParameterValue":v} for k,v in prior.items()],
            "Tags":[{"Key":k,"Value":v} for k,v in sorted(tags.items())],"NotificationARNs":[]}
        after=dict(prior,ArtifactKey=c.code_values(scope,candidate)["S3Key"],ArtifactVersion=candidate["zip_version"])
        self.summary={"StackId":self.sid,"StackName":scope["stack"],"ChangeSetName":self.phase,"ChangeSetId":self.cid,
            "Status":"CREATE_COMPLETE","ExecutionStatus":"AVAILABLE","CreationTime":dt.datetime.fromtimestamp(NOW-1,dt.timezone.utc),
            "Parameters":[{"ParameterKey":k,"ParameterValue":v} for k,v in after.items()],
            "Capabilities":["CAPABILITY_NAMED_IAM"],"NotificationARNs":[],"Tags":copy.deepcopy(self.stack["Tags"])}
        self.rows=[]
        oc,nc=c.code_values(scope,previous),c.code_values(scope,candidate)
        for name,suffix in (("DotFunction","dot"),("BotFunction","bot")):
            details=[]
            for field,key in (("S3Key","ArtifactKey"),("S3ObjectVersion","ArtifactVersion")):
                details.append({"Evaluation":"Static","ChangeSource":"ParameterReference","CausingEntity":key,
                    "Target":{"Attribute":"Properties","Name":"Code","Path":"/Properties/Code/"+field,
                    "RequiresRecreation":"Never","AttributeChangeType":"Modify","BeforeValue":oc[field],"AfterValue":nc[field]}})
            self.rows.append({"Type":"Resource","ResourceChange":{"LogicalResourceId":name,
                "PhysicalResourceId":scope["stack"]+"-"+suffix,"ResourceType":"AWS::Lambda::Function","Action":"Modify",
                "Replacement":"False","Scope":["Properties"],"Details":details,
                "BeforeContext":json.dumps({"Properties":{"Code":oc,"Timeout":"30","Environment":{"Variables":{"KEEP":"same"}}}}),
                "AfterContext":json.dumps({"Properties":{"Code":nc,"Timeout":"30","Environment":{"Variables":{"KEEP":"same"}}}})}})
        self.extra_sets=[]
        self.journal={"request":c.expected_create(scope,previous,candidate,self.sid,new,tags,TOKEN),
                      "response":{"Id":self.cid,"StackId":self.sid}}
        self.paged=True;self.describe_calls=0;self.stack_calls=0;self.get_calls=[]
    def describe_stacks(self,**args):
        assert args=={"StackName":self.sid}
        self.stack_calls+=1
        return {"Stacks":[copy.deepcopy(self.stack)]}
    def get_template(self,**args):
        assert args["StackName"]==self.sid and args["TemplateStage"] in ("Original","Processed")
        self.get_calls.append(args)
        if "ChangeSetName" in args:
            assert args["ChangeSetName"]==self.cid
            obj=self.new
        else:obj=self.old
        return {"TemplateBody":json.dumps(obj)}
    def list_change_sets(self,**args):
        assert args["StackName"]==self.sid
        return {"Summaries":[{"StackId":self.sid,"ChangeSetId":self.cid,"ChangeSetName":self.phase,
            "Status":"CREATE_COMPLETE","ExecutionStatus":"AVAILABLE"}]+copy.deepcopy(self.extra_sets)}
    def describe_change_set(self,**args):
        assert args["ChangeSetName"]==self.cid and args["StackName"]==self.sid and args["IncludePropertyValues"] is True
        self.describe_calls+=1
        p=copy.deepcopy(self.summary)
        if self.paged:
            if "NextToken" not in args:
                p.update(Changes=copy.deepcopy(self.rows[:1]),NextToken="next")
            else:
                assert args["NextToken"]=="next"
                p["Changes"]=copy.deepcopy(self.rows[1:])
        else:p["Changes"]=copy.deepcopy(self.rows)
        return p

class ChangeSetTests(unittest.TestCase):
    def setUp(self):
        x=f.TemplateTests();x.setUp()
        self.scope=x.scope;self.previous=x.previous;self.s3=x.s3
        # Complete earlier template registration in the fake S3 setup.
        result=x.register()
        self.candidate=result["candidate"]
        self.old=json.loads(x.previous_raw)
        key=pilot.names(r.binding(self.scope,self.candidate))["tplkey"]
        self.new=json.loads(dict(self.s3.objects[(self.scope["bucket"],key)])[self.candidate["template_version"]])
        self.provider=Provider(self.scope,self.previous,self.candidate,self.old,self.new)
    def inspect(self,**kwargs):
        values=dict(first_handoff=True,now=NOW);values.update(kwargs)
        return c.inspect(self.provider,self.s3,self.scope,self.previous,self.candidate,self.provider.sid,
                         self.provider.journal,**values)
    def fail(self,pattern):
        count=len(self.s3.puts)
        with self.assertRaisesRegex(ValueError,pattern):self.inspect()
        self.assertEqual(count,len(self.s3.puts))
    def test_exact_review_and_approval_recheck(self):
        before=len(self.s3.puts)
        result=self.inspect()
        self.assertEqual("provider_changeset_review_only",result["state"])
        self.assertFalse(result["aws_action_authorized"])
        self.assertEqual(2,len(result["change_set_changes"]))
        self.assertEqual(4,self.provider.describe_calls)
        self.assertFalse("parameters" in result)
        self.assertTrue(result["remaining_gates"])
        ready=c.compare_approval(self.provider,self.s3,self.scope,self.previous,self.candidate,self.provider.sid,
               self.provider.journal,first_handoff=True,now=NOW,approved_changeset_id=self.provider.cid,
               approved_review_hash=r.canonical_hash(result))
        self.assertFalse(ready["aws_action_authorized"])
        self.assertEqual(before,len(self.s3.puts))
    def test_rotation_role_readback(self):
        self.provider=Provider(self.scope,self.previous,self.candidate,self.old,self.new,first=False)
        self.assertEqual(r.rotation_role_arn(self.scope),self.inspect(first_handoff=False)["current_stack_role"])
        self.fail("stack_identity_role_status")
    def test_wrong_template_url_or_role(self):
        for key in ("TemplateURL","RoleARN"):
            old=self.provider.journal["request"][key];self.provider.journal["request"][key]+="wrong"
            self.fail("controlled_create_request_mismatch");self.provider.journal["request"][key]=old
    def test_noecho_subject_cannot_change(self):
        p=next(p for p in self.provider.journal["request"]["Parameters"] if p["ParameterKey"]=="DotSubject")
        p.clear();p.update(ParameterKey="DotSubject",ParameterValue="different")
        self.fail("controlled_create_request_mismatch")
    def test_unmasked_subject_blocks_without_output(self):
        p=next(p for p in self.provider.summary["Parameters"] if p["ParameterKey"]=="DotSubject")
        p["ParameterValue"]="sensitive-fixture"
        self.fail("unmasked_or_unknown_subject")
    def test_closed_parameter_gate(self):
        next(p for p in self.provider.stack["Parameters"] if p["ParameterKey"]=="IngressEnabled")["ParameterValue"]="YES"
        self.fail("stack_parameters_not_closed")
    def test_other_parameter_cannot_change(self):
        next(p for p in self.provider.summary["Parameters"] if p["ParameterKey"]=="PilotApproved")["ParameterValue"]="YES"
        self.fail("changed_noncode_parameter_or_tag")
    def test_tag_change(self):
        self.provider.summary["Tags"][0]["Value"]="different"
        self.fail("changed_noncode_parameter_or_tag")
    def test_wrong_create_response_id(self):
        self.provider.journal["response"]["Id"]="arn:aws:cloudformation:ap-northeast-1:123456789012:changeSet/wrong/"+CID
        self.fail("created_changeset_id")
    def test_additional_changeset(self):
        self.provider.extra_sets.append({"ChangeSetId":"extra"})
        self.fail("additional_or_missing_changeset")
    def test_unavailable_status(self):
        self.provider.summary["ExecutionStatus"]="OBSOLETE"
        self.fail("described_changeset_identity")
    def test_unknown_nested_or_drift_mode(self):
        self.provider.summary["IncludeNestedStacks"]=True
        self.fail("unsupported_changeset_mode")
    def test_template_mismatch_processed(self):
        orig=self.provider.get_template
        def get(**kw):
            r=orig(**kw)
            if kw["TemplateStage"]=="Processed" and "ChangeSetName" in kw:
                v=json.loads(r["TemplateBody"]);v["Resources"]["BotFunction"]["Properties"]["Timeout"]+=1
                r["TemplateBody"]=json.dumps(v)
            return r
        self.provider.get_template=get
        self.fail("provider_template_mismatch")
    def test_replacement_or_nonlambda(self):
        x=self.provider.rows[0]["ResourceChange"]
        x["Replacement"]="Conditional";self.fail("resource_not_exact_code_only")
        x["Replacement"]="False";x["ResourceType"]="AWS::IAM::Role";self.fail("resource_not_exact_code_only")
    def test_missing_extra_or_dynamic_details(self):
        d=self.provider.rows[0]["ResourceChange"]["Details"]
        old=d.pop();self.fail("incomplete_code_properties");d.append(old)
        d[0]["Evaluation"]="Dynamic";self.fail("unknown_change_detail")
    def test_noncode_context_change(self):
        x=self.provider.rows[0]["ResourceChange"]
        ctx=json.loads(x["AfterContext"]);ctx["Properties"]["Timeout"]="60";x["AfterContext"]=json.dumps(ctx)
        self.fail("noncode_resource_context_changed")
    def test_wrong_code_value_or_path(self):
        target=self.provider.rows[0]["ResourceChange"]["Details"][0]["Target"]
        target["AfterValue"]="wrong";self.fail("opaque_property_value|property_value_mismatch")
        target["Path"]="/Properties/Environment";self.fail("outside_code_property_path")
    def test_missing_second_function(self):
        self.provider.paged=False;self.provider.rows.pop()
        self.fail("changeset_cardinality")
    def test_unknown_page_identity(self):
        orig=self.provider.describe_change_set
        def desc(**kw):
            v=orig(**kw)
            if "NextToken" in kw:v["StackId"]="wrong"
            return v
        self.provider.describe_change_set=desc
        self.fail("described_changeset_identity")
    def test_changed_after_initial_review(self):
        orig=self.provider.describe_stacks
        def read(**kw):
            r=orig(**kw)
            if self.provider.stack_calls==2:r["Stacks"][0]["StackStatus"]="UPDATE_IN_PROGRESS"
            return r
        self.provider.describe_stacks=read
        self.fail("stack_identity_role_status")
    def test_controlled_create_boolean_types(self):
        self.provider.journal["request"]["IncludeNestedStacks"]=0
        self.fail("controlled_create_request_mismatch")
    def test_same_classification_different_raw_evidence_invalidates_approval(self):
        reviewed=self.inspect()
        x=self.provider.rows[0]["ResourceChange"]
        for key in ("BeforeContext","AfterContext"):
            obj=json.loads(x[key]);obj["Properties"]["Timeout"]="90";x[key]=json.dumps(obj)
        changed=self.inspect()
        self.assertEqual(reviewed["change_set_changes"],changed["change_set_changes"])
        self.assertNotEqual(reviewed["private_provider_evidence_sha256"],changed["private_provider_evidence_sha256"])
        with self.assertRaisesRegex(ValueError,"approved_review_mismatch"):
            c.compare_approval(self.provider,self.s3,self.scope,self.previous,self.candidate,self.provider.sid,
               self.provider.journal,first_handoff=True,now=NOW,approved_changeset_id=self.provider.cid,
               approved_review_hash=r.canonical_hash(reviewed))
    def test_approval_hash_and_exact_id(self):
        result=self.inspect()
        for cid,digest in (("wrong",r.canonical_hash(result)),(self.provider.cid,"0"*64)):
            with self.assertRaisesRegex(ValueError,"approved_review_mismatch"):
                c.compare_approval(self.provider,self.s3,self.scope,self.previous,self.candidate,self.provider.sid,
                    self.provider.journal,first_handoff=True,now=NOW,approved_changeset_id=cid,approved_review_hash=digest)

if __name__=="__main__":unittest.main()
