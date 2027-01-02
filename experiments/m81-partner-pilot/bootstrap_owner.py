"""Owner-only, future approved bootstrap. DO NOT execute as part of offline tests.
Creates one closed API, private versioned artifact bucket, optional closed
Cognito pool, scoped IAM boundary/policy/role and user's finite pilot grants.
No secret is read, no API stage/route is created, no webhook call. Client config
and CFN changesets are subsequent gates. Explicit confirmation required.
"""
from __future__ import annotations
import argparse
import base64
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import secrets
import subprocess
import time
from urllib.parse import unquote
import bootstrap_policy as p

PREFLIGHT_NAMES={"AssistantBridgePreflight","M81Preflight"}
PREFLIGHT_ACTIONS={"cloudshell:CreateEnvironment","cloudshell:CreateSession",
 "cloudshell:GetEnvironmentStatus","cloudshell:StartEnvironment","cloudshell:PutCredentials",
 "lambda:GetAccountSettings"}
POLICY_PATH="/assistant-bridge/"

class Stop(RuntimeError): pass
def need(ok,message):
    if not ok: raise Stop(message)

class Owner:
    def __init__(self,journal,runner=subprocess.run):
        self.journal=journal;self.runner=runner
    def note(self,step,status,details=None):
        event={"time":p.iso(int(time.time())),"step":step,"status":status}
        if details: event["details"]=details
        with self.journal.open("a",encoding="utf-8") as f:
            f.write(json.dumps(event,separators=(",",":"))+"\n");f.flush();os.fsync(f.fileno())
    def call(self,step,*args,write=False,not_found=None):
        if write: self.note(step,"attempted")
        env={**os.environ,"AWS_REGION":p.REGION,"AWS_DEFAULT_REGION":p.REGION,
             "AWS_PAGER":"","AWS_MAX_ATTEMPTS":"1","AWS_CLI_AUTO_PROMPT":"off"}
        cmd=["aws","--region",p.REGION,"--output","json","--no-cli-pager","--cli-connect-timeout","10","--cli-read-timeout","30",*args]
        r=self.runner(cmd,env=env,capture_output=True,text=True,check=False)
        if r.returncode:
            if not write and not_found and not_found in r.stderr:
                return None
            self.note(step,"failed_or_unknown")
            raise Stop("stop_at_"+step+"; do not retry; inspect private journal and exact resource state")
        try: out=json.loads(r.stdout) if r.stdout.strip() else {}
        except ValueError:
            self.note(step,"response_unknown")
            raise Stop("invalid_response_"+step+"; do not retry")
        if write: self.note(step,"returned")
        return out
    def record(self,step,**fields):
        self.note(step,"verified",fields)

def preflight(owner):
    ci=owner.call("caller","sts","get-caller-identity")
    account=ci["Account"]
    need(ci["Arn"]==f"arn:aws:iam::{account}:root","root session required")
    summary=owner.call("root_mfa","iam","get-account-summary")["SummaryMap"]
    need(summary.get("AccountMFAEnabled")==1,"root MFA not registered")
    need(summary.get("AccountAccessKeysPresent")==0,"root access keys present or status unknown; review")
    who=owner.call("admin_user","iam","get-user","--user-name","admin")["User"]
    mfa=owner.call("admin_mfa","iam","list-mfa-devices","--user-name","admin")
    need(bool(mfa.get("MFADevices")),"admin MFA missing")
    need(not owner.call("admin_managed","iam","list-attached-user-policies","--user-name","admin").get("AttachedPolicies"),"admin already has managed permissions; manual review")
    need(not owner.call("admin_groups","iam","list-groups-for-user","--user-name","admin").get("Groups"),"admin group memberships need review")
    names=owner.call("inline","iam","list-user-policies","--user-name","admin").get("PolicyNames",[])
    need(set(names)<=PREFLIGHT_NAMES,"unrelated admin inline policy; unchanged; review")
    for name in names:
        doc=owner.call("preflight_inline_read","iam","get-user-policy","--user-name","admin","--policy-name",name)["PolicyDocument"]
        if type(doc) is str:doc=json.loads(unquote(doc))
        actions=set()
        for st in doc.get("Statement",[]):
            need(st.get("Effect")=="Allow" and st.get("Resource")=="*" and
                 st.get("Condition")=={"StringEquals":{"aws:RequestedRegion":p.REGION}},
                 "preflight policy differs; manual review")
            aa=st.get("Action");actions.update(aa if type(aa) is list else [aa])
        need(actions==PREFLIGHT_ACTIONS,"preflight policy actions differ; no modification")
    need(not owner.call("admin_access_keys","iam","list-access-keys","--user-name","admin").get("AccessKeyMetadata"),"admin long-term keys must not be used; review")
    lim=owner.call("quota","lambda","get-account-settings")["AccountLimit"]["UnreservedConcurrentExecutions"]
    need(type(lim) is int and lim>=102,"unreserved Lambda concurrency <102")
    return account,who["Arn"]

def put_artifact(o,bucket,key,source,stage,account):
    raw=Path(source).read_bytes();checksum=base64.b64encode(hashlib.sha256(raw).digest()).decode("ascii")
    out=o.call(stage,"s3api","put-object","--bucket",bucket,"--key",key,
               "--body",str(source),"--server-side-encryption","AES256","--checksum-sha256",checksum,
               "--if-none-match","*","--expected-bucket-owner",account,write=True)
    v=out.get("VersionId")
    need(p.match(v,r"(?!null$)[A-Za-z0-9_+./=-]{1,256}"),"artifact unversioned or version unsupported; stop")
    o.record(stage,key=key,version=v,sha256=hashlib.sha256(raw).hexdigest())
    head=o.call(stage+"_head","s3api","head-object","--bucket",bucket,"--key",key,"--version-id",v,
                "--checksum-mode","ENABLED","--expected-bucket-owner",account)
    need(head.get("VersionId")==v and head.get("ChecksumSHA256")==checksum and head.get("ContentLength")==len(raw),"artifact SHA/version readback mismatch")
    return v

def verify_api(o,stack,api_id):
    got=o.call("closed_api_readback","apigatewayv2","get-api","--api-id",api_id)
    need(got.get("ApiId")==api_id and got.get("Name")==stack+"-api" and
         got.get("ProtocolType")=="HTTP" and got.get("DisableExecuteApiEndpoint") is True and
         got.get("Tags",{}).get("Purpose")=="AssistantBridge" and got.get("Tags",{}).get("Feed")==stack,"closed API readback mismatch")
    for what in ("stages","routes","integrations","authorizers"):
        need(not o.call("empty_"+what,"apigatewayv2","get-"+what,"--api-id",api_id).get("Items"),"API contains unexpected children")

def verify_identity(owner,stack,pool_id):
    read=owner.call("closed_identity_readback","cognito-idp","describe-user-pool","--user-pool-id",pool_id)["UserPool"]
    need(read.get("Id")==pool_id and read.get("Name")==stack+"-identity" and read.get("UserPoolTier")=="ESSENTIALS"
         and read.get("AdminCreateUserConfig",{}).get("AllowAdminCreateUserOnly") is True and
         not read.get("Domain") and not read.get("CustomDomain") and
         read.get("DcrConfiguration",{}).get("EnableStatus","Disabled")=="Disabled","identity not closed")

def local_artifacts(directory,expected):
    paths={n:directory/n for n in ("template.json","iam-boundaries.json","partner-pilot.zip")}
    for n,path in paths.items():
        need(path.is_file() and not path.is_symlink(),"missing artifact "+n)
        need(p.digest(path)==expected[n],"artifact sha mismatch "+n)
    return paths

def check_iam_collisions(owner,stack,identity_mode):
    role_names=[stack+"-"+x for x in ("dot","bot","deployment")]
    for name in role_names:
        need(owner.call("role_collision","iam","get-role","--role-name",name,not_found="NoSuchEntity") is None,"role name already present")
    suffixes=["dot-boundary","bot-boundary","deployment-core","deployment-iam-api","deployment-artifacts",
              "operator-deploy","operator-custody","operator-cleanup"]
    if identity_mode=="cognito": suffixes.append("operator-identity")
    actual=owner.call("policy_inventory","iam","list-policies","--scope","Local").get("Policies",[])
    need(not ({stack+"-"+x for x in suffixes}&{x.get("PolicyName") for x in actual}),"policy name already present")
    return suffixes

def inspect_initial(args,owner):
    bundle=args.bundle.resolve()
    files=local_artifacts(bundle,{"template.json":args.template_sha256,"iam-boundaries.json":args.boundary_sha256,
                                  "partner-pilot.zip":args.zip_sha256})
    account,admin_arn=preflight(owner)
    stack=args.stack
    need(p.match(stack,r"assistant-bridge-p1-[a-z0-9][a-z0-9-]{7,11}"),"invalid stack name")
    bucket=stack+"-artifacts"
    # Exact names checked before write; no adoption of any existing object.
    need(owner.call("stack_collision","cloudformation","describe-stacks","--stack-name",stack,not_found="does not exist") is None,"stack name already present; never adopt")
    need(owner.call("bucket_collision","s3api","head-bucket","--bucket",bucket,not_found="(404)") is None,"bucket already present; never adopt")
    need(not any(x.get("Name")==stack+"-api" for x in owner.call("api_inventory","apigatewayv2","get-apis").get("Items",[])),
         "API name already present; never adopt")
    if args.identity_mode=="cognito":
        need(not any(x.get("Name")==stack+"-identity" for x in owner.call("pool_inventory","cognito-idp","list-user-pools","--max-results","60").get("UserPools",[])),
             "pool name already present; never adopt")
    suffixes=check_iam_collisions(owner,stack,args.identity_mode)
    return {"files":files,"account":account,"admin_arn":admin_arn,"stack":stack,"bucket":bucket,"suffixes":suffixes}

def create_closed_stage(args,owner,plan):
    # This function is called only after the caller's explicit stage gate.
    files,account,admin_arn,stack,bucket=(plan[k] for k in ("files","account","admin_arn","stack","bucket"))
    now=int(time.time());end=now+args.days*p.DAY
    tags=json.dumps({"Purpose":"AssistantBridge","Feed":stack})
    api=owner.call("create_closed_api","apigatewayv2","create-api","--name",stack+"-api","--protocol-type","HTTP",
                   "--disable-execute-api-endpoint","--tags",tags,write=True)
    api_id=api.get("ApiId");need(p.match(api_id,r"[a-z0-9]{8,32}"),"API ID not confirmed")
    owner.record("api",api_id=api_id);verify_api(owner,stack,api_id)
    b={"account":account,"admin_arn":admin_arn,"stack":stack,"api_id":api_id,"bucket":bucket,
       "zip_sha256":args.zip_sha256,"start":now,"end":end}
    if args.identity_mode=="cognito":
        pool=owner.call("create_closed_identity","cognito-idp","create-user-pool","--pool-name",stack+"-identity",
             "--user-pool-tier","ESSENTIALS","--admin-create-user-config","AllowAdminCreateUserOnly=true",
             "--deletion-protection","INACTIVE","--user-pool-tags",tags,write=True)["UserPool"]
        pool_id=pool.get("Id");need(p.match(pool_id,r"ap-northeast-1_[A-Za-z0-9]+"),"pool ID not confirmed")
        b["pool_id"]=pool_id;owner.record("identity",pool_id=pool_id)
        verify_identity(owner,stack,pool_id)
    owner.call("create_dedicated_bucket","s3api","create-bucket","--bucket",bucket,
               "--create-bucket-configuration","LocationConstraint="+p.REGION,write=True)
    owner.record("bucket",bucket=bucket)
    owner.call("block_public","s3api","put-public-access-block","--bucket",bucket,
          "--public-access-block-configuration","BlockPublicAcls=true,IgnorePublicAcls=true,BlockPublicPolicy=true,RestrictPublicBuckets=true",write=True)
    owner.call("bucket_encryption","s3api","put-bucket-encryption","--bucket",bucket,
               "--server-side-encryption-configuration",json.dumps({"Rules":[{"ApplyServerSideEncryptionByDefault":{"SSEAlgorithm":"AES256"}}]}),write=True)
    owner.call("versioning","s3api","put-bucket-versioning","--bucket",bucket,"--versioning-configuration","Status=Enabled",write=True)
    block=owner.call("bucket_block_read","s3api","get-public-access-block","--bucket",bucket)["PublicAccessBlockConfiguration"]
    need(owner.call("bucket_region","s3api","get-bucket-location","--bucket",bucket).get("LocationConstraint")==p.REGION and
         block=={"BlockPublicAcls":True,"IgnorePublicAcls":True,"BlockPublicPolicy":True,"RestrictPublicBuckets":True} and
         owner.call("bucket_versioning_read","s3api","get-bucket-versioning","--bucket",bucket).get("Status")=="Enabled","bucket guard mismatch")
    return b


def stage_artifacts(args,owner,plan,b):
    files,account,bucket=plan["files"],plan["account"],plan["bucket"]
    b=dict(b)
    zipkey=p.names(b)["zipkey"]
    b["zip_version"]=put_artifact(owner,bucket,zipkey,files["partner-pilot.zip"],"stage_zip",account)
    template=p.render_template(json.loads(files["template.json"].read_text()),b)
    target=args.output/"deployment-template.json";p.write(target,template)
    b["template_sha256"]=p.digest(target)
    tplkey=p.names(b)["tplkey"]
    b["template_version"]=put_artifact(owner,bucket,tplkey,target,"stage_template",account)
    # The generator does not use credentials or networking. Persist exact binding first.
    p.write(args.output/"binding.json",b)
    return b

def delegate_stage(args,owner,plan,b):
    # The legacy caller has just verified closed resources; the staged runner
    # independently re-reads them before calling this function.
    files,account,stack,api_id,suffixes=plan["files"],plan["account"],plan["stack"],b["api_id"],plan["suffixes"]
    pol=p.make_policies(b,json.loads(files["iam-boundaries.json"].read_text()))
    for name,value in pol.items():
        p.write(args.output/(name+".json"),value)
    # Validation is AWS-side but read-only; if error/security warning stop before IAM writes.
    for name in pol:
        if name=="deployment-trust":continue
        vp=owner.call("validate_policy_"+name,"accessanalyzer","validate-policy",
                      "--policy-type","IDENTITY_POLICY","--policy-document","file://"+str(args.output/(name+".json")))
        findings=vp.get("findings",[])
        if any(f.get("findingType") in ("ERROR","SECURITY_WARNING") for f in findings):
            owner.record("policy_review",policy=name,issue_codes=[x.get("issueCode") for x in findings])
            raise Stop("policy review required; no IAM grant attached")
    for name in suffixes:
        out=owner.call("create_policy_"+name,"iam","create-policy","--path",POLICY_PATH,"--policy-name",stack+"-"+name,
                       "--policy-document","file://"+str(args.output/(name+".json")),write=True)["Policy"]
        expected=f"arn:aws:iam::{account}:policy{POLICY_PATH}{stack}-{name}"
        need(out.get("Arn")==expected,"policy ARN mismatch")
        owner.record("policy",arn=expected)
        version=owner.call("policy_default_version","iam","get-policy","--policy-arn",expected)["Policy"]["DefaultVersionId"]
        doc=owner.call("policy_document_readback","iam","get-policy-version","--policy-arn",expected,"--version-id",version)["PolicyVersion"]["Document"]
        if type(doc) is str:doc=json.loads(unquote(doc))
        need(doc==pol[name],"IAM policy document mismatch")
    n=p.names(b)
    out=owner.call("create_deployment_role","iam","create-role","--path",POLICY_PATH,"--role-name",stack+"-deployment",
           "--assume-role-policy-document","file://"+str(args.output/"deployment-trust.json"),write=True)["Role"]
    need(out.get("Arn")==n["cfrole"],"deployment role ARN mismatch")
    owner.record("deployment_role",arn=n["cfrole"])
    trust=owner.call("trust_readback","iam","get-role","--role-name",stack+"-deployment")["Role"]["AssumeRolePolicyDocument"]
    if type(trust) is str:trust=json.loads(unquote(trust))
    need(trust==pol["deployment-trust"],"deployment role trust mismatch")
    for arn in n["deployment_policies"].values():
        owner.call("attach_deployment_policy","iam","attach-role-policy","--role-name",stack+"-deployment","--policy-arn",arn,write=True)
    # No arbitrary operator role/policy management. Exact managed grants enable only after all reads.
    attached=owner.call("deployment_role_readback","iam","list-attached-role-policies","--role-name",stack+"-deployment").get("AttachedPolicies",[])
    need({v["PolicyArn"] for v in attached}==set(n["deployment_policies"].values()),"role policy readback mismatch")
    verify_api(owner,stack,api_id)
    for arn in n["grants"].values():
        owner.call("attach_finite_operator_grant","iam","attach-user-policy","--user-name","admin","--policy-arn",arn,write=True)
    attached=owner.call("operator_readback","iam","list-attached-user-policies","--user-name","admin").get("AttachedPolicies",[])
    need({v["PolicyArn"] for v in attached}==set(n["grants"].values()),"operator grant readback mismatch")
    owner.note("bootstrap","closed_and_verified")
    print("PASS: closed API/bootstrap verified; NO stage/routes, NO webhook/secret, NO CFN stack. Sign out root.")
    print("Transfer only private binding.json to your own admin CloudShell. Keep journal private; report PASS only.")


def run(args,owner):
    plan=inspect_initial(args,owner)
    stack=plan["stack"]
    print("Root/MFA/admin/quota/unique-name checks passed. Future resource creation is a separate explicit gate.")
    print("Creates ONLY: one CLOSED HTTP API, private versioned staging bucket, scoped IAM bootstrap,"+
          (" and closed Essentials Cognito pool" if args.identity_mode=="cognito" else " no IdP")+". No stage, no route, no secret, no dispatch.")
    print("Maximum approved pilot 7 days. Estimated 7-day scenario US$0.074 (+optional alarm US$0.10; IdP/tax extra), not a hard cap.")
    need(input("Confirm prior approval + root MFA sign-in: type CREATE "+stack+": ")=="CREATE "+stack,"not approved")
    b=create_closed_stage(args,owner,plan)
    b=stage_artifacts(args,owner,plan,b)
    delegate_stage(args,owner,plan,b)

def main():
    a=argparse.ArgumentParser(description=__doc__)
    a.add_argument("--bundle",type=Path,required=True);a.add_argument("--output",type=Path,required=True)
    a.add_argument("--stack",required=True);a.add_argument("--days",type=int,choices=range(1,8),required=True)
    a.add_argument("--identity-mode",choices=("cognito","external"),required=True)
    for flag in ("template-sha256","boundary-sha256","zip-sha256"):a.add_argument("--"+flag,required=True)
    args=a.parse_args()
    # Existing journal/output is a deliberate no-resume fence.
    args.output=args.output.resolve()
    args.output.mkdir(mode=0o700,parents=False,exist_ok=False)
    owner=Owner(args.output/"private-journal.jsonl")
    try:
        run(args,owner)
    except (Stop,ValueError,KeyError,TypeError,OSError,KeyboardInterrupt) as exc:
        owner.note("overall","stopped_or_unknown")
        print("STOP: "+str(exc) if isinstance(exc,Stop) else "STOP: unexpected state; do not retry")
        print("Do not re-run create. Review local private journal; retain closed state and identify exact residual objects.")
        raise SystemExit(1)

if __name__=="__main__":
    raise SystemExit("STOP: the staged candidate uses bootstrap_staged.py; direct one-shot execution remains in the earlier fixed edition.")
