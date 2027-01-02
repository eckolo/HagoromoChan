"""Read-only reconciliation of the completed, closed 7197b1f1 bootstrap.

Owner runs this in their root CloudShell, alongside the original verified
bundle. No AWS writes or automatic cleanup; private result is a review aid.
"""
from __future__ import annotations
import argparse, json, os, sys, time
from pathlib import Path
from urllib.parse import unquote
import bootstrap_owner as o
import bootstrap_policy as p
import bootstrap_staged as s

FIXED="7197b1f14f9570c1f57bb309b92a38f877385c05"
STACK="assistant-bridge-p1-8dfdd65860"

class ReadOnly:
    def __init__(self,owner): self.owner=owner
    def call(self,step,*args,not_found=None,**kw):
        o.need(not kw and len(args)>=2 and args[1].startswith(("get-","list-","describe-","head-")),
               "inventory attempted a non-read operation")
        return self.owner.call(step,*args,not_found=not_found)

def seq(response,key):
    o.need(type(response) is dict and not response.get("NextToken") and not response.get("PaginationToken")
           and response.get("IsTruncated") is not True and response.get("Truncated") is not True,
           "incomplete "+key)
    v=response.get(key,[])
    o.need(type(v) is list,"invalid "+key)
    return v

def doc(v):
    return json.loads(unquote(v)) if isinstance(v,str) else v

def load_history(directory):
    plan=s.load_plan(directory)
    o.need(plan["git_commit"]==FIXED and plan["stack"]==STACK
           and plan["identity_mode"]=="cognito","wrong fixed pilot")
    # The verified versioning timestamp is used ONLY to validate historical
    # records, not to extend a real grant or authorize current writes.
    marker=s.read_json(directory/"closed.verified.json")
    historic=marker["artifacts_not_before"]
    b=s.checked_binding(directory,plan,now=historic)
    verified=s.read_json(directory/"delegation.verified.json")
    s.exact(verified,{"stage","plan_hash","binding_hash"},"delegation receipt schema")
    o.need(verified=={"stage":"delegation_verified","plan_hash":s.sha(plan),
                     "binding_hash":s.sha(b)},"delegation receipt mismatch")
    files=o.local_artifacts(Path(plan["bundle"]),plan["expected"])
    expected=p.make_policies(b,json.loads(files["iam-boundaries.json"].read_text()))
    for key,value in expected.items():
        o.need(s.read_json(directory/(key+".json"))==value,"original IAM document mismatch")
    return plan,b,files,expected

def inspect(owner,plan,b,files,expected,directory):
    r=ReadOnly(owner)
    call=r.call
    account,stack=b["account"],b["stack"]
    names=p.names(b)
    caller=call("root_identity","sts","get-caller-identity")
    o.need(caller.get("Account")==account and caller.get("Arn")==f"arn:aws:iam::{account}:root",
           "exact root session required")
    summary=call("root_account_summary","iam","get-account-summary")["SummaryMap"]
    o.need(summary.get("AccountMFAEnabled")==1 and summary.get("AccountAccessKeysPresent")==0,
           "root account security changed")
    who=call("admin_identity","iam","get-user","--user-name","admin")["User"]
    o.need(who.get("Arn")==b["admin_arn"] and not who.get("PermissionsBoundary"),
           "admin identity or boundary changed")
    o.need(bool(seq(call("admin_mfa","iam","list-mfa-devices","--user-name","admin"),"MFADevices")),
           "admin MFA absent")
    o.need(not seq(call("admin_keys","iam","list-access-keys","--user-name","admin"),"AccessKeyMetadata")
           and not seq(call("admin_groups","iam","list-groups-for-user","--user-name","admin"),"Groups"),
           "admin keys/groups changed")
    attached=seq(call("admin_attachments","iam","list-attached-user-policies","--user-name","admin"),"AttachedPolicies")
    o.need({x["PolicyArn"] for x in attached}==set(names["grants"].values()),"admin grants changed")
    inline_names=seq(call("admin_inline_names","iam","list-user-policies","--user-name","admin"),"PolicyNames")
    o.need(set(inline_names)<=o.PREFLIGHT_NAMES,"unrelated admin inline policy")
    for key in inline_names:
        policy=doc(call("admin_preflight_document","iam","get-user-policy","--user-name","admin",
                        "--policy-name",key)["PolicyDocument"])
        actions=set()
        for st in policy.get("Statement",[]):
            o.need(st.get("Effect")=="Allow" and st.get("Resource")=="*" and
                   st.get("Condition")=={"StringEquals":{"aws:RequestedRegion":p.REGION}},
                   "preflight policy changed")
            aa=st["Action"]
            actions.update(aa if isinstance(aa,list) else [aa])
        o.need(actions==o.PREFLIGHT_ACTIONS,"preflight actions changed")
    # Match closed state, two artifact checksums, and original rendered template.
    s.verify_closed_state(r,plan,b,files,directory)
    api=seq(call("api_name_inventory","apigatewayv2","get-apis"),"Items")
    o.need([a.get("ApiId") for a in api if a.get("Name")==stack+"-api"]==[b["api_id"]],
           "API name is not unique")
    for kind in ("deployments",):
        o.need(not seq(call("api_empty_"+kind,"apigatewayv2","get-"+kind,
                            "--api-id",b["api_id"]),"Items"),"unexpected API children")
    pools=seq(call("pool_name_inventory","cognito-idp","list-user-pools","--max-results","60"),"UserPools")
    o.need([x.get("Id") for x in pools if x.get("Name")==stack+"-identity"]==[b["pool_id"]],
           "pool name is not unique")
    pool=call("pool_exact","cognito-idp","describe-user-pool","--user-pool-id",b["pool_id"])["UserPool"]
    o.need(pool.get("DeletionProtection")=="INACTIVE" and
           pool.get("UserPoolTags")=={"Purpose":"AssistantBridge","Feed":stack},"pool tags/protection changed")
    for verb,key in (("list-identity-providers","Providers"),("list-groups","Groups"),
                     ("list-cimd-policies","CIMDPolicies")):
        o.need(not seq(call("pool_empty_"+key,"cognito-idp",verb,"--user-pool-id",b["pool_id"]),key),
               "unexpected pool children")
    bucket_args=("--bucket",b["bucket"],"--expected-bucket-owner",account)
    versions=call("bucket_versions","s3api","list-object-versions",*bucket_args)
    objects={(x["Key"],x["VersionId"]) for x in seq(versions,"Versions")}
    exact={(names["zipkey"],b["zip_version"]),(names["tplkey"],b["template_version"])}
    o.need(objects==exact and len(seq(versions,"Versions"))==2 and not seq(versions,"DeleteMarkers"),
           "bucket contains unexpected versions or delete markers")
    o.need(not seq(call("bucket_pending_multipart","s3api","list-multipart-uploads",*bucket_args),"Uploads"),
           "bucket has multipart uploads")
    role=call("deployment_role","iam","get-role","--role-name",stack+"-deployment")["Role"]
    o.need(role.get("Arn")==names["cfrole"] and not role.get("PermissionsBoundary")
           and doc(role.get("AssumeRolePolicyDocument"))==expected["deployment-trust"],
           "deployment role changed")
    role_attached=seq(call("deployment_attachments","iam","list-attached-role-policies","--role-name",stack+"-deployment"),"AttachedPolicies")
    o.need({x["PolicyArn"] for x in role_attached}==set(names["deployment_policies"].values())
           and not seq(call("deployment_inline","iam","list-role-policies","--role-name",stack+"-deployment"),"PolicyNames")
           and not seq(call("deployment_profiles","iam","list-instance-profiles-for-role","--role-name",stack+"-deployment"),"InstanceProfiles"),
           "deployment role has unexpected dependencies")
    arns={**{k+"-boundary":v for k,v in names["bounds"].items()},
          **{k if k.startswith("deployment-") else "deployment-"+k:v for k,v in names["deployment_policies"].items()},
          **{k if k.startswith("operator-") else "operator-"+k:v for k,v in names["grants"].items()}}
    o.need(set(arns)==set(expected)-{"deployment-trust"},"policy name mismatch")
    actual=seq(call("policy_inventory","iam","list-policies","--scope","Local"),"Policies")
    matching={x.get("Arn") for x in actual if x.get("PolicyName","").startswith(stack+"-")}
    o.need(matching==set(arns.values()),"unexpected pilot named policy")
    for key,arn in sorted(arns.items()):
        pol=call("policy_exact","iam","get-policy","--policy-arn",arn)["Policy"]
        ver=pol["DefaultVersionId"]
        vs=seq(call("policy_versions","iam","list-policy-versions","--policy-arn",arn),"Versions")
        o.need(pol.get("Arn")==arn and len(vs)==1 and vs[0].get("IsDefaultVersion") is True
               and vs[0].get("VersionId")==ver,"policy version set changed")
        pv=call("policy_document","iam","get-policy-version","--policy-arn",arn,"--version-id",ver)
        o.need(doc(pv["PolicyVersion"]["Document"])==expected[key],"policy document changed")
        e=call("policy_consumers","iam","list-entities-for-policy","--policy-arn",arn,"--policy-usage-filter","PermissionsPolicy")
        u={x["UserName"] for x in seq(e,"PolicyUsers")}
        roles={x["RoleName"] for x in seq(e,"PolicyRoles")}
        o.need(not seq(e,"PolicyGroups") and
               u==({"admin"} if arn in names["grants"].values() else set()) and
               roles==({stack+"-deployment"} if arn in names["deployment_policies"].values() else set()),
               "policy has unexpected consumers")
        bound=call("policy_boundaries","iam","list-entities-for-policy","--policy-arn",arn,"--policy-usage-filter","PermissionsBoundary")
        o.need(not any(seq(bound,k) for k in ("PolicyUsers","PolicyRoles","PolicyGroups")),
               "policy used as boundary elsewhere")
    for suffix in ("dot","bot"):
        o.need(call("runtime_role_absent","iam","get-role","--role-name",stack+"-"+suffix,not_found="NoSuchEntity") is None,
               "runtime role exists")
        o.need(call("runtime_lambda_absent","lambda","get-function-configuration","--function-name",stack+"-"+suffix,
                    "--query","FunctionName",not_found="ResourceNotFoundException") is None,"runtime lambda exists")
    o.need(call("stack_absent","cloudformation","describe-stacks","--stack-name",stack,
                "--query","Stacks[].StackName",not_found="does not exist") is None,"CFN stack exists")
    o.need(call("table_absent","dynamodb","describe-table","--table-name",stack+"-ledger",
                "--query","Table.TableName",not_found="ResourceNotFoundException") is None,"runtime table exists")
    param=call("webhook_parameter_metadata","ssm","describe-parameters","--parameter-filters",
               json.dumps([{"Key":"Name","Option":"Equals","Values":["/assistant-bridge/"+stack+"/webhook"]}]))
    o.need(not seq(param,"Parameters"),"unexpected webhook parameter")
    logs=call("runtime_log_inventory","logs","describe-log-groups","--log-group-name-prefix","/aws/lambda/"+stack+"-",
              "--query","{logGroups:logGroups[].{logGroupName:logGroupName}}")
    o.need(not seq(logs,"logGroups"),"unexpected runtime logs")
    quota=call("quota","lambda","get-account-settings")["AccountLimit"]["UnreservedConcurrentExecutions"]
    o.need(type(quota) is int and quota>=102,"account quota changed")
    return {"schema":1,"source_commit":FIXED,"binding_hash":s.sha(b),
            "stack":stack,"api_id":b["api_id"],"pool_id":b["pool_id"],"bucket":b["bucket"],
            "object_versions":[{"key":k,"version":v} for k,v in sorted(exact)],
            "deployment_role":names["cfrole"],"deployment_policies":sorted(names["deployment_policies"].values()),
            "admin_grants":sorted(names["grants"].values()),"all_policies":sorted(arns.values()),
            "preflight_inline":sorted(inline_names),"admin_arn":b["admin_arn"],"quota":quota,
            "result":"closed_exact_inventory_only"}

def main():
    a=argparse.ArgumentParser(description=__doc__)
    a.add_argument("--output",type=Path,required=True)
    args=a.parse_args()
    os.umask(0o077)
    try:
        directory=args.output
        o.need(not directory.is_symlink(),"output symlink")
        directory=directory.resolve()
        with s.locked(directory):
            plan,b,files,expected=load_history(directory)
            s.private_file(directory/"private-journal.jsonl")
            result=inspect(o.Owner(directory/"private-journal.jsonl"),plan,b,files,expected,directory)
            target=directory/("cleanup-inventory-"+str(time.time_ns())+".json")
            s.sealed_write(target,result)
            print("PASS: scope verified; AWS writes 0; cleanup not executed.")
            print("API 1 / Cognito 1 / S3 bucket 1 (versions 2) / IAM deployment role 1 / managed policies "+str(len(result["all_policies"]))+
                  " / finite admin grants "+str(len(result["admin_grants"]))+" / preflight inline "+str(len(result["preflight_inline"])))
            print("No runtime stack, Lambda, table, webhook, log groups. Admin/MFA and quota to retain.")
            print("Inventory digest:",s.sha(result))
    except (o.Stop,ValueError,KeyError,TypeError,OSError,KeyboardInterrupt) as ex:
        print("STOP: "+str(ex) if isinstance(ex,o.Stop) else "STOP: unexpected inventory result")
        print("AWS writes 0; no cleanup executed. Keep private records local.")
        sys.exit(1)

if __name__=="__main__": main()
