"""Owner-gated teardown of only the exact previously inventoried closed pilot.

Do not run without owner approval, the fixed inventory digest, and root MFA.
No automatic retry/resume on uncertain AWS write. Preserve account identities,
quota, all unrelated resources, and the private original journal.
"""
from __future__ import annotations
import argparse, json, os, sys, time
from pathlib import Path
import bootstrap_owner as o
import bootstrap_policy as p
import bootstrap_staged as s
import root_cleanup_inventory as c

def select_inventory(directory,digest):
    o.need(p.match(digest,r"[0-9a-f]{64}"),"invalid inventory digest")
    matches=[]
    for path in directory.glob("cleanup-inventory-*.json"):
        v=s.read_json(path)
        if s.sha(v)==digest: matches.append(v)
    o.need(len(matches)==1,"inventory digest does not select exactly one private record")
    return matches[0]

def read_retry(predicate,label,*,sleep=time.sleep):
    # Read-only eventual consistency checks; NEVER repeat a deletion.
    for i in range(5):
        if predicate(): return
        if i<4: sleep(2)
    raise o.Stop(label+" not yet confirmed; observe exact state, do not rerun")

def cleanup(directory,owner,digest,ask=input,sleep=time.sleep):
    s.no_attempt(directory,"cleanup")
    prior=select_inventory(directory,digest)
    plan,b,files,expected=c.load_history(directory)
    current=c.inspect(owner,plan,b,files,expected,directory)
    o.need(current==prior,"current provider state differs from reviewed inventory")
    stack=b["stack"]; n=p.names(b); account=b["account"]
    bucket_args=("--bucket",b["bucket"],"--expected-bucket-owner",account)
    r=c.ReadOnly(owner)
    def call(step,*argv,not_found=None):return r.call(step,*argv,not_found=not_found)
    def write(step,*argv):return owner.call(step,*argv,write=True)
    def absent(step,*argv,not_found):return call(step,*argv,not_found=not_found) is None
    def wait(fn,label):read_retry(fn,label,sleep=sleep)
    print("Reviewed exact pilot:",stack,"digest:",digest)
    print("Delete: closed API 1; empty Cognito 1; dedicated S3 bucket + exact 2 versions;",
          "deployment role 1; managed policies",len(current["all_policies"]),
          "; finite admin grants",len(current["admin_grants"]),"; project preflight inline",len(current["preflight_inline"]))
    print("Preserve root/admin identities, MFA, account quota; no unrelated resource changes.")
    o.need(ask("Confirm reviewed root cleanup: type CLEANUP "+stack+" "+digest+": ")=="CLEANUP "+stack+" "+digest,
           "cleanup not approved")
    # Read the entire inventory a second time after the human gate, before any write.
    o.need(c.inspect(owner,plan,b,files,expected,directory)==prior,"provider state changed after confirmation")
    s.sealed_write(directory/"cleanup.attempted.json",{"stage":"cleanup_attempted","inventory_hash":digest,
        "binding_hash":s.sha(b)})
    for arn in current["admin_grants"]:
        write("detach_old_admin_grant","iam","detach-user-policy","--user-name","admin","--policy-arn",arn)
    wait(lambda:not c.seq(call("admin_grants_removed","iam","list-attached-user-policies","--user-name","admin"),"AttachedPolicies"),
         "admin finite grants removal")
    for arn in current["deployment_policies"]:
        write("detach_old_deployment_policy","iam","detach-role-policy","--role-name",stack+"-deployment","--policy-arn",arn)
    wait(lambda:not c.seq(call("deployment_policies_removed","iam","list-attached-role-policies","--role-name",stack+"-deployment"),"AttachedPolicies"),
         "deployment policy detachment")
    o.need(not c.seq(call("deployment_inline_recheck","iam","list-role-policies","--role-name",stack+"-deployment"),"PolicyNames")
           and not c.seq(call("deployment_profiles_recheck","iam","list-instance-profiles-for-role","--role-name",stack+"-deployment"),"InstanceProfiles"),
           "unexpected deployment dependency")
    write("delete_exact_deployment_role","iam","delete-role","--role-name",stack+"-deployment")
    wait(lambda:absent("deployment_role_absence","iam","get-role","--role-name",stack+"-deployment",not_found="NoSuchEntity"),
         "deployment role removal")
    for arn in current["all_policies"]:
        for mode in ("PermissionsPolicy","PermissionsBoundary"):
            def unused():
                v=call("policy_consumers_recheck","iam","list-entities-for-policy","--policy-arn",arn,"--policy-usage-filter",mode)
                return not any(c.seq(v,k) for k in ("PolicyUsers","PolicyRoles","PolicyGroups"))
            wait(unused,"policy still attached or used as boundary")
        key=arn.split("/")[-1][len(stack)+1:]
        pol=call("policy_recheck","iam","get-policy","--policy-arn",arn)["Policy"]
        versions=c.seq(call("policy_version_recheck","iam","list-policy-versions","--policy-arn",arn),"Versions")
        o.need(pol.get("Arn")==arn and len(versions)==1 and versions[0].get("IsDefaultVersion") is True
               and versions[0].get("VersionId")==pol["DefaultVersionId"],"policy versions changed")
        pv=call("policy_document_recheck","iam","get-policy-version","--policy-arn",arn,"--version-id",pol["DefaultVersionId"])
        o.need(c.doc(pv["PolicyVersion"]["Document"])==expected[key],"policy changed after inventory")
        write("delete_exact_policy","iam","delete-policy","--policy-arn",arn)
        wait(lambda:absent("policy_absence","iam","get-policy","--policy-arn",arn,not_found="NoSuchEntity"),"policy removal")
    # Recheck closed physical resources and their artifact checksums immediately
    # before deletion. No wildcard/bulk/rm operations, no credential reading.
    s.verify_closed_state(r,plan,b,files,directory)
    exact={(x["key"],x["version"]) for x in current["object_versions"]}
    def bucket_versions():
        v=call("bucket_versions_recheck","s3api","list-object-versions",*bucket_args)
        o.need(not c.seq(v,"DeleteMarkers"),"unexpected delete marker")
        o.need(not c.seq(call("multipart_recheck","s3api","list-multipart-uploads",*bucket_args),"Uploads"),"unexpected multipart upload")
        rows=c.seq(v,"Versions"); values={(x["Key"],x["VersionId"]) for x in rows}
        o.need(len(rows)==len(values),"duplicate bucket version listing")
        return values
    o.need(bucket_versions()==exact,"bucket version set changed")
    remaining=set(exact)
    for key,version in sorted(exact):
        write("delete_exact_object_version","s3api","delete-object",*bucket_args,"--key",key,"--version-id",version)
        remaining.remove((key,version))
        wait(lambda:bucket_versions()==remaining,"exact object version deletion")
    o.need(not bucket_versions(),"bucket not empty")
    write("delete_exact_bucket","s3api","delete-bucket",*bucket_args)
    wait(lambda:absent("bucket_absence","s3api","head-bucket",*bucket_args,not_found="(404)"),"bucket deletion")
    o.verify_identity(r,stack,b["pool_id"])
    pool=call("pool_recheck","cognito-idp","describe-user-pool","--user-pool-id",b["pool_id"])["UserPool"]
    o.need(pool.get("DeletionProtection")=="INACTIVE" and
           pool.get("UserPoolTags")=={"Purpose":"AssistantBridge","Feed":stack},"pool changed")
    for verb,key in (("list-user-pool-clients","UserPoolClients"),("list-users","Users"),
                     ("list-resource-servers","ResourceServers"),("list-identity-providers","Providers"),
                     ("list-groups","Groups"),("list-cimd-policies","CIMDPolicies")):
        o.need(not c.seq(call("pool_empty_recheck","cognito-idp",verb,"--user-pool-id",b["pool_id"]),key),
               "pool contains unexpected dependents")
    write("delete_exact_pool","cognito-idp","delete-user-pool","--user-pool-id",b["pool_id"])
    wait(lambda:absent("pool_absence","cognito-idp","describe-user-pool","--user-pool-id",b["pool_id"],
                      not_found="ResourceNotFoundException"),"pool removal")
    o.verify_api(r,stack,b["api_id"])
    o.need(not c.seq(call("api_deployments_recheck","apigatewayv2","get-deployments","--api-id",b["api_id"]),"Items"),
           "unexpected API deployments")
    write("delete_exact_api","apigatewayv2","delete-api","--api-id",b["api_id"])
    wait(lambda:absent("api_absence","apigatewayv2","get-api","--api-id",b["api_id"],not_found="NotFoundException"),
         "API removal")
    # Remove only the project-specific, original inline read-only policy.
    names=c.seq(call("inline_names_recheck","iam","list-user-policies","--user-name","admin"),"PolicyNames")
    o.need(set(names)==set(current["preflight_inline"]) and set(names)<=o.PREFLIGHT_NAMES,"admin inline names changed")
    for key in current["preflight_inline"]:
        policy=c.doc(call("inline_doc_recheck","iam","get-user-policy","--user-name","admin","--policy-name",key)["PolicyDocument"])
        actions=set()
        for st in policy.get("Statement",[]):
            o.need(st.get("Effect")=="Allow" and st.get("Resource")=="*" and
                   st.get("Condition")=={"StringEquals":{"aws:RequestedRegion":p.REGION}},"inline doc changed")
            aa=st["Action"]; actions.update(aa if isinstance(aa,list) else [aa])
        o.need(actions==o.PREFLIGHT_ACTIONS,"inline actions changed")
        write("delete_exact_preflight_inline","iam","delete-user-policy","--user-name","admin","--policy-name",key)
    wait(lambda:not c.seq(call("admin_inline_removed","iam","list-user-policies","--user-name","admin"),"PolicyNames"),
         "preflight inline removal")
    # Independent aggregate absence and retained account identity checks.
    o.need(not [x for x in c.seq(call("final_policies","iam","list-policies","--scope","Local"),"Policies")
                  if x.get("PolicyName","").startswith(stack+"-")],"residual pilot policy")
    o.need(not [x for x in c.seq(call("final_roles","iam","list-roles","--path-prefix","/assistant-bridge/"),"Roles")
                  if x.get("RoleName","").startswith(stack+"-")],"residual pilot role")
    o.need(not [x for x in c.seq(call("final_apis","apigatewayv2","get-apis"),"Items")
                  if x.get("ApiId")==b["api_id"] or x.get("Name")==stack+"-api"],"residual API")
    o.need(not [x for x in c.seq(call("final_pools","cognito-idp","list-user-pools","--max-results","60"),"UserPools")
                  if x.get("Id")==b["pool_id"] or x.get("Name")==stack+"-identity"],"residual pool")
    o.need(not [x for x in c.seq(call("final_buckets","s3api","list-buckets"),"Buckets")
                  if x.get("Name")==b["bucket"]],"residual bucket")
    o.need(call("final_admin","iam","get-user","--user-name","admin")["User"]["Arn"]==b["admin_arn"]
           and bool(c.seq(call("final_mfa","iam","list-mfa-devices","--user-name","admin"),"MFADevices"))
           and not c.seq(call("final_admin_grants","iam","list-attached-user-policies","--user-name","admin"),"AttachedPolicies")
           and not c.seq(call("final_admin_inline","iam","list-user-policies","--user-name","admin"),"PolicyNames"),
           "admin not preserved or old grants remain")
    quota=call("final_quota","lambda","get-account-settings")["AccountLimit"]["UnreservedConcurrentExecutions"]
    o.need(quota==prior["quota"],"quota changed during cleanup")
    result={"stage":"cleanup_verified","inventory_hash":digest,"binding_hash":s.sha(b),"quota":quota,
            "scope":"exact previously inventoried pilot; root/admin identity retained"}
    s.sealed_write(directory/"cleanup.verified.json",result)
    print("PASS: exact old pilot assets and permissions retired; admin/MFA/quota retained.")
    print("No new authority or AWS resources created. Keep private audit records; root admin delegation is separate.")

def main():
    a=argparse.ArgumentParser(description=__doc__);a.add_argument("--output",type=Path,required=True)
    a.add_argument("--inventory-digest",required=True);args=a.parse_args();os.umask(0o077)
    try:
        o.need(not args.output.is_symlink(),"output symlink")
        directory=args.output.resolve()
        with s.locked(directory):
            s.private_file(directory/"private-journal.jsonl")
            cleanup(directory,o.Owner(directory/"private-journal.jsonl"),args.inventory_digest)
    except (o.Stop,ValueError,KeyError,TypeError,OSError,KeyboardInterrupt) as ex:
        print("STOP: "+str(ex) if isinstance(ex,o.Stop) else "STOP: unexpected cleanup state")
        print("Do not rerun mutation; inspect exact private journal and residual state.")
        sys.exit(1)

if __name__=="__main__": main()
