"""Scope contracts and actual fake-provider call coverage, not AWS IAM."""
import copy
import json
import unittest
import native_runtime_permissions as p
import native_runtime_closure as c
import native_registrar_permissions as n
import test_native_registrar_permissions as ev
import test_native_runtime_closure as f
import test_native_release_changeset as cf
import release_authority as r
import bootstrap_policy as pilot

class RuntimePermissionTests(unittest.TestCase):
    def setUp(self):
        self.fixture=f.ClosureTests();self.fixture.setUp();self.x=self.fixture
        self.scope=self.x.scope; self.release=self.x.previous
        self.names=pilot.names(r.binding(self.scope,self.release))
        self.resource=self.render()
        self.mapping=self.render(mapping_inventory=True)
        self.ctx={"aws:RequestedRegion":pilot.REGION,"aws:SecureTransport":"true",
                  "aws:CurrentTime":n.timestamp(cf.NOW)}
        self.item_ctx=dict(self.ctx,**{"dynamodb:LeadingKeys":["partner#"+self.scope["stack"]],
                                     "dynamodb:EnclosingOperation":"TransactGetItems"})
    def render(self,**kwargs):
        kw=dict(start=cf.NOW-1,end=cf.NOW+899,now=cf.NOW);kw.update(kwargs)
        return p.render(self.scope,self.release,self.x.cfn.sid,cf.TOKEN,**kw)
    def allowed(self,role,act,res,ctx=None,extra=False):
        return all(ev.effective(role[k],act,res,ctx if ctx is not None else self.ctx,extra_grant=extra)
                   for k in ("policy","boundary"))
    def assert_allowed(self,role,act,res,ctx=None):
        self.assertTrue(self.allowed(role,act,res,ctx),(act,res,ctx))
    def assert_denied(self,role,act,res,ctx=None):
        self.assertFalse(self.allowed(role,act,res,ctx,extra=True),(act,res,ctx))
    def test_resource_observer_exact_reads(self):
        for acts,resources in p.exact_resources(self.names,self.x.cfn.sid):
            for a in acts:
                for res in ev.ls(resources):self.assert_allowed(self.resource,a,res)
        self.assert_allowed(self.resource,"dynamodb:GetItem",self.names["table"],self.item_ctx)
    def test_no_accountwide_mapping_on_exact_observer(self):
        self.assert_denied(self.resource,"lambda:ListEventSourceMappings","*")
        self.assertFalse(self.resource["mapping_inventory_accountwide_read"])
        self.assertTrue(self.mapping["mapping_inventory_accountwide_read"])
        self.assertTrue(self.mapping["mapping_inventory_requires_separate_owner_review"])
        self.assert_allowed(self.mapping,"lambda:ListEventSourceMappings","*")
        self.assert_denied(self.mapping,"lambda:ListFunctions","*")
        self.assert_denied(self.mapping,"lambda:GetFunctionConfiguration",self.names["functions"][0])
        self.assert_denied(self.mapping,"dynamodb:GetItem",self.names["table"],self.item_ctx)
    def test_no_other_resources_even_with_extra_grant(self):
        for a,res in [("cloudformation:DescribeStacks",self.x.cfn.sid+"2"),
                      ("apigateway:GET",self.names["api"]+"/routes/other"),
                      ("apigateway:GET",self.names["api"]+"-other"),
                      ("apigateway:GET",self.names["api"]+"/deployments"),
                      ("lambda:GetPolicy",self.names["functions"][0]+":1"),
                      ("lambda:ListAliases",self.names["functions"][0]+"-other"),
                      ("dynamodb:DescribeTable",self.names["table"]+"-other"),
                      ("dynamodb:GetItem",self.names["table"]+"-other")]:
            self.assert_denied(self.resource,a,res,self.item_ctx)
    def test_exact_transaction_partition_keys(self):
        table=self.names["table"];action="dynamodb:GetItem"
        for updates in ({"dynamodb:LeadingKeys":["other"]},
                        {"dynamodb:LeadingKeys":["partner#"+self.scope["stack"],"other"]},
                        {"dynamodb:LeadingKeys":[]},
                        {"dynamodb:EnclosingOperation":"TransactWriteItems"},
                        {"dynamodb:EnclosingOperation":"GetItem"},
                        {"dynamodb:EnclosingOperation":["TransactGetItems","other"]}):
            self.assert_denied(self.resource,action,table,dict(self.item_ctx,**updates))
        for key in ("dynamodb:LeadingKeys","dynamodb:EnclosingOperation"):
            ctx=dict(self.item_ctx);del ctx[key]
            self.assert_denied(self.resource,action,table,ctx)
    def test_time_transport_region_missing_exact(self):
        for role,act,res in ((self.resource,"apigateway:GET",self.names["api"]),
                             (self.mapping,"lambda:ListEventSourceMappings","*")):
            for k,wrong in (("aws:RequestedRegion","us-east-1"),("aws:SecureTransport","false"),
                            ("aws:CurrentTime",n.timestamp(cf.NOW+899))):
                ctx=dict(self.ctx);ctx[k]=wrong;self.assert_denied(role,act,res,ctx)
                del ctx[k];self.assert_denied(role,act,res,ctx)
            self.assert_denied(role,act,res,dict(self.ctx,**{"aws:CurrentTime":n.timestamp(cf.NOW-2)}))
    def test_no_writes_or_extra_read_even_with_external_grant(self):
        for role in (self.resource,self.mapping):
            for a in ("cloudformation:CreateChangeSet","cloudformation:ExecuteChangeSet","lambda:InvokeFunction",
                      "lambda:UpdateFunctionCode","lambda:PutFunctionConcurrency","lambda:GetFunction",
                      "lambda:CreateEventSourceMapping","apigateway:PATCH","dynamodb:PutItem","dynamodb:Scan",
                      "dynamodb:DeleteItem","dynamodb:UpdateTimeToLive","iam:CreatePolicyVersion","iam:PassRole",
                      "ssm:GetParameter","secretsmanager:GetSecretValue","sts:AssumeRole","s3:GetObjectVersion"):
                self.assert_denied(role,a,self.names["table"],self.item_ctx)
    def test_fixed_trust_and_boundaries(self):
        self.assertNotEqual(self.mapping["trusted_runner_arn"],self.resource["trusted_runner_arn"])
        for role in (self.resource,self.mapping):
            trust=role["trust"]["Statement"][0]
            self.assertEqual(trust["Principal"]["AWS"],role["trusted_runner_arn"])
            self.assertEqual(trust["Condition"]["ArnEquals"]["aws:PrincipalArn"],role["trusted_runner_arn"])
            self.assertNotIn("codebuild.amazonaws.com",json.dumps(trust))
            self.assertFalse(role["aws_action_authorized"])
            self.assertEqual(900,role["session_duration_seconds"])
            for doc in (role["policy"],role["boundary"]):
                self.assertLessEqual(len(json.dumps(doc,separators=(",",":"))),6144)
        newer=self.render(start=cf.NOW,end=cf.NOW+900)
        self.assertEqual(self.resource["trust"],newer["trust"])
        self.assertEqual(self.resource["boundary"],newer["boundary"])
        self.assertNotEqual(self.resource["policy"],newer["policy"])
    def test_window_and_exact_stack_validation(self):
        for args in (dict(start=cf.NOW-5,end=cf.NOW+900),dict(now=cf.NOW+899),
                     dict(mapping_inventory="yes")):
            with self.assertRaises(ValueError):self.render(**args)
        with self.assertRaisesRegex(ValueError,"stack_id"):
            p.render(self.scope,self.release,self.x.cfn.sid+"bad",cf.TOKEN,start=cf.NOW,end=cf.NOW+900,now=cf.NOW)
    def test_distinct_adapter_client(self):
        with self.assertRaisesRegex(ValueError,"mapping_inventory_requires_separate_client"):
            c.inspect(self.x.cfn,self.x.rt,self.x.rt,self.x.rt,self.scope,self.release,self.x.cfn.sid,
                      self.x.template,mapping_client=self.x.rt,first_handoff=True,now=cf.NOW)
    def test_real_fake_provider_calls_each_policy(self):
        x=self.x; rt=x.rt; cfn=x.cfn; calls=[]
        def wrap(obj,method,action,resource,*,role=None,ctx=None):
            orig=getattr(obj,method)
            def check(**kw):
                res=resource(kw) if callable(resource) else resource
                self.assert_allowed(role or self.resource,action,res,ctx)
                calls.append(action)
                return orig(**kw)
            setattr(obj,method,check)
        wrap(cfn,"describe_stacks","cloudformation:DescribeStacks",lambda k:k["StackName"])
        for m,suffix in (("get_api",""),("get_routes","/routes"),("get_stages","/stages"),
                         ("get_integrations","/integrations"),("get_authorizers","/authorizers")):
            wrap(rt,m,"apigateway:GET",self.names["api"]+suffix)
        for m,a in (("get_function_configuration","GetFunctionConfiguration"),("get_function_concurrency","GetFunctionConcurrency"),
                    ("get_policy","GetPolicy"),("list_aliases","ListAliases"),("list_versions_by_function","ListVersionsByFunction"),
                    ("list_function_url_configs","ListFunctionUrlConfigs"),("list_function_event_invoke_configs","ListFunctionEventInvokeConfigs")):
            wrap(rt,m,"lambda:"+a,lambda k:k["FunctionName"])
        wrap(x.mapping,"list_event_source_mappings","lambda:ListEventSourceMappings","*",role=self.mapping)
        for m,a in (("describe_table","DescribeTable"),("describe_time_to_live","DescribeTimeToLive")):
            wrap(rt,m,"dynamodb:"+a,self.names["table"])
        wrap(rt,"transact_get_items","dynamodb:GetItem",self.names["table"],ctx=self.item_ctx)
        out=x.inspect();self.assertIsNone(out["no_inflight"]);self.assertFalse(out["aws_action_authorized"])
        self.assertEqual(set(calls),set(p.CF+p.API+p.LAMBDA+p.TABLE+p.ITEM+p.MAPPINGS))
        self.assertEqual(4,calls.count("lambda:ListEventSourceMappings"))

if __name__=="__main__":unittest.main()
