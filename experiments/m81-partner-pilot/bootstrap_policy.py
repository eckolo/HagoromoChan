"""Offline generator for the AssistantBridge one-shot AWS delegation.
No AWS imports, credentials, or network. All input identifiers are non-secret.
Generated policies are candidates pending AWS ValidatePolicy and actual narrow
CloudShell readback. The owner bootstrap (separate script) is NOT run by tests.
"""
from __future__ import annotations
import argparse
import copy
import datetime as dt
import hashlib
import json
import re
from pathlib import Path
from urllib.parse import quote

REGION="ap-northeast-1"
ROOT=Path(__file__).resolve().parent
GATES=("PilotApproved","MetadataEnabled","IngressEnabled","DispatchEnabled")
PHASES=("initial","metadata","ingress","dispatch","close")
VERSION="2012-10-17"
DAY=86400

def require(ok,msg="binding_invalid"):
    if not ok: raise ValueError(msg)

def match(value,pattern):
    return type(value) is str and re.fullmatch(pattern,value) is not None

def iso(epoch):
    return dt.datetime.fromtimestamp(epoch,dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()

def policy(statements):
    return {"Version":VERSION,"Statement":statements}

def stmt(sid,actions,resources,conditions=None):
    out={"Sid":sid,"Effect":"Allow","Action":actions,"Resource":resources}
    if conditions: out["Condition"]=conditions
    return out

def cond(deadline,region=False,mfa=False,extra=None):
    c={"DateLessThan":{"aws:CurrentTime":deadline}}
    if region: c["StringEquals"]={"aws:RequestedRegion":REGION}
    if mfa: c["Bool"]={"aws:MultiFactorAuthPresent":"true"}
    for op,kv in (extra or {}).items():
        c.setdefault(op,{}).update(kv)
    return c

def validate(b,full=True):
    require(match(b["account"],r"[0-9]{12}"))
    require(match(b["stack"],r"assistant-bridge-p1-[a-z0-9][a-z0-9-]{7,11}") and len(b["stack"])<=52)
    require(match(b["api_id"],r"[a-z0-9]{8,32}"))
    require(match(b["bucket"],r"assistant-bridge-[a-z0-9-]{8,45}") and len(b["bucket"])<=63)
    require(match(b["zip_sha256"],r"[0-9a-f]{64}"))
    require(match(b["zip_version"],r"(?!null$)[A-Za-z0-9_+./=-]{1,256}"))
    require(type(b["start"]) is int and type(b["end"]) is int and 0<b["start"]<b["end"]<=2147483647)
    require(b["end"]-b["start"]<=7*DAY)
    require(match(b["admin_arn"],rf"arn:aws:iam::{b['account']}:user/(?:[A-Za-z0-9+=,.@_-]+/)*admin"))
    if b.get("pool_id") is not None:
        require(match(b["pool_id"],r"ap-northeast-1_[A-Za-z0-9]+"))
    if full:
        require(match(b["template_sha256"],r"[0-9a-f]{64}"))
        require(match(b["template_version"],r"(?!null$)[A-Za-z0-9_+./=-]{1,256}"))
    return b

def names(b):
    a,s,api=b["account"],b["stack"],b["api_id"]
    iam=f"arn:aws:iam::{a}"
    cf=f"arn:aws:cloudformation:{REGION}:{a}:stack/{s}/*"
    apiarn=f"arn:aws:apigateway:{REGION}::/apis/{api}"
    bucket="arn:aws:s3:::"+b["bucket"]
    zipkey="assistant-bridge/"+b["zip_sha256"]+".zip"
    tplkey="assistant-bridge/"+b.get("template_sha256","")+".json"
    return {"roles":{r:f"{iam}:role/assistant-bridge/{s}-{r}" for r in ("dot","bot")},
            "bounds":{r:f"{iam}:policy/assistant-bridge/{s}-{r}-boundary" for r in ("dot","bot")},
            "cfrole":f"{iam}:role/assistant-bridge/{s}-deployment",
            "deployment_policies":{v:f"{iam}:policy/assistant-bridge/{s}-{v}" for v in ("deployment-core","deployment-iam-api","deployment-artifacts")},
            "grants":{v:f"{iam}:policy/assistant-bridge/{s}-{v}" for v in (("operator-deploy","operator-custody","operator-cleanup","operator-identity") if b.get("pool_id") else ("operator-deploy","operator-custody","operator-cleanup"))},
            "stack":cf,"table":f"arn:aws:dynamodb:{REGION}:{a}:table/{s}-ledger",
            "functions":[f"arn:aws:lambda:{REGION}:{a}:function:{s}-{r}" for r in ("dot","bot")],
            "logs":[f"arn:aws:logs:{REGION}:{a}:log-group:/aws/lambda/{s}-{r}" for r in ("dot","bot")],
            "api":apiarn,"bucket":bucket,"zipkey":zipkey,"tplkey":tplkey,
            "ziparn":bucket+"/"+zipkey,"tplarn":bucket+"/"+tplkey,
            "tplurl":f"https://s3.{REGION}.amazonaws.com/{b['bucket']}/{tplkey}?versionId="+quote(b.get("template_version",""),safe=""),
            "parameter":f"arn:aws:ssm:{REGION}:{a}:parameter/assistant-bridge/{s}/webhook",
            "url":f"https://{api}.execute-api.{REGION}.amazonaws.com"}

def render_template(source,b):
    validate(b,False); n=names(b)
    t=copy.deepcopy(source)
    require("Api" not in t["Resources"],"precreated_api_required")
    vals={"FeedId":b["stack"],"PilotStartEpoch":b["start"],"PilotEndEpoch":b["end"],
          "ArtifactBucket":b["bucket"],"ArtifactKey":n["zipkey"],"ArtifactVersion":b["zip_version"],
          "ApiId":b["api_id"],"DotAudience":n["url"]+"/mcp/dot","BotAudience":n["url"]+"/mcp/bot"}
    if b.get("pool_id"):
        issuer=f"https://cognito-idp.{REGION}.amazonaws.com/{b['pool_id']}"
        for word,role in (("Dot","dot"),("Bot","bot")):
            vals[word+"Issuer"]=issuer
            vals[word+"Scope"]=n["url"]+"/mcp/"+role+"/operate"
    for key,val in vals.items():
        require(key in t["Parameters"],"template_parameter_missing")
        t["Parameters"][key]["AllowedValues"]=[val]
    # Preserve all resources, rules, conditions, and gate parameters unchanged.
    return t

def make_policies(b,bound_source):
    validate(b); n=names(b); a,s=b["account"],b["stack"]
    end,clean=iso(b["end"]),iso(b["end"]+DAY)
    C=lambda extra=None:cond(end,region=True,extra=extra)
    D=lambda extra=None:cond(clean,region=True,extra=extra)
    I=lambda extra=None:cond(end,extra=extra)
    J=lambda extra=None:cond(clean,extra=extra)
    O=lambda extra=None:cond(end,region=True,mfa=True,extra=extra)
    P=lambda extra=None:cond(clean,region=True,mfa=True,extra=extra)
    M=lambda extra=None:cond(end,mfa=True,extra=extra)
    N=lambda extra=None:cond(clean,mfa=True,extra=extra)
    sub={"__ACCOUNT_ID__":a,"__STACK__":s,"__FEED__":s,"__PILOT_END_ISO__":end}
    raw=json.dumps(bound_source)
    for key,val in sub.items(): raw=raw.replace(key,val)
    require("__" not in raw,"boundary_placeholder_remaining")
    bounds=json.loads(raw)
    require(set(bounds)=={"dot","bot"} and all(x["Version"]==VERSION for x in bounds.values()),"boundary_schema")
    roles=list(n["roles"].values());boundaries=list(n["bounds"].values())
    # API ID is already fixed by the owner. No /apis collection permission.
    collections=[n["api"]+"/"+x for x in ("routes","integrations","authorizers","stages")]
    children=[p+"/*" for p in collections if not p.endswith("/stages")]+[n["api"]+"/stages/$default"]
    stage_tag_arn=f"arn:aws:apigateway:{REGION}::/tags/"+n["api"]+"/stages/$default"
    log_resources=n["logs"]+[x+":*" for x in n["logs"]]
    cf=[
      stmt("ReadFunctions",["lambda:GetFunction","lambda:GetFunctionConfiguration","lambda:GetFunctionConcurrency","lambda:GetPolicy","lambda:ListTags"],n["functions"],D()),
      stmt("WriteFunctions",["lambda:CreateFunction","lambda:UpdateFunctionCode","lambda:UpdateFunctionConfiguration","lambda:PutFunctionConcurrency","lambda:TagResource","lambda:UntagResource"],n["functions"],C()),
      stmt("InvokeGrantOnlyApiGateway","lambda:AddPermission",n["functions"],C({"StringEquals":{"lambda:Principal":"apigateway.amazonaws.com"}})),
      stmt("RemoveFunctions",["lambda:RemovePermission","lambda:DeleteFunctionConcurrency","lambda:DeleteFunction"],n["functions"],D()),
      stmt("ReadLedger",["dynamodb:DescribeTable","dynamodb:ListTagsOfResource"],n["table"],D()),
      stmt("WriteLedger",["dynamodb:CreateTable","dynamodb:UpdateTable","dynamodb:TagResource","dynamodb:UntagResource"],n["table"],C()),
      stmt("RemoveLedger","dynamodb:DeleteTable",n["table"],D()),
      stmt("ReadLogGroups",["logs:DescribeLogGroups"],"*",D()), # API requires broad resource
      stmt("ReadExactLogTags",["logs:ListTagsForResource","logs:ListTagsLogGroup"],log_resources,D()),
      stmt("CreateLogGroups",["logs:CreateLogGroup","logs:PutRetentionPolicy","logs:TagResource","logs:UntagResource","logs:TagLogGroup","logs:UntagLogGroup"],log_resources,C()),
      stmt("RemoveLogGroups","logs:DeleteLogGroup",log_resources,D()),
      stmt("ReadRuntimeRoles",["iam:GetRole","iam:GetRolePolicy","iam:ListRolePolicies","iam:ListAttachedRolePolicies","iam:ListRoleTags"],roles,J()),
      stmt("ReadExactBoundaries",["iam:GetPolicy","iam:GetPolicyVersion"],boundaries,J()),
      stmt("DeleteRuntimeRoles",["iam:DeleteRolePolicy","iam:DeleteRole"],roles,J()),
      stmt("PassRuntimeRoles","iam:PassRole",roles,I({"StringEquals":{"iam:PassedToService":"lambda.amazonaws.com"}})),
      stmt("ReadExactApi",["apigateway:GET"],[n["api"],*collections,*children,stage_tag_arn],D()),
      stmt("CreateExactApiChildren","apigateway:POST",collections,C()),
      stmt("UpdateExactApiChildren","apigateway:PATCH",children,C()),
      stmt("TagExactStage",["apigateway:POST","apigateway:DELETE"],stage_tag_arn,C()),
      stmt("RemoveExactApiChildren","apigateway:DELETE",children,D()),
      stmt("GetVersionedZip","s3:GetObjectVersion",n["ziparn"],C({"StringEquals":{"s3:VersionId":b["zip_version"]}})),
      stmt("GetVersionedTemplate","s3:GetObjectVersion",n["tplarn"],D({"StringEquals":{"s3:VersionId":b["template_version"]}})),
    ]
    for role in ("dot","bot"):
        cf.append(stmt("CreateAndSet"+role.title()+"Role",["iam:CreateRole","iam:PutRolePolicy"],n["roles"][role],I({"StringEquals":{"iam:PermissionsBoundary":n["bounds"][role]}})))
    cf.append(stmt("TagExactRuntimeRoles",["iam:TagRole","iam:UntagRole"],roles,I()))
    # Root-created deployment role is never directly assumable by operator.
    trust={"Version":VERSION,"Statement":[{"Effect":"Allow","Principal":{"Service":"cloudformation.amazonaws.com"},"Action":"sts:AssumeRole"}]}
    changes=[s+"-"+p for p in PHASES]
    op=[
      stmt("PreflightReadExactRole","iam:GetRole",n["cfrole"],M()),
      stmt("ReadStack",["cloudformation:DescribeStacks","cloudformation:DescribeStackEvents","cloudformation:ListStackResources","cloudformation:DescribeChangeSet","cloudformation:ListChangeSets"],n["stack"],P()),
      stmt("CreateApprovedChangeSet","cloudformation:CreateChangeSet",n["stack"],O({"StringEquals":{"cloudformation:RoleArn":n["cfrole"],"cloudformation:TemplateUrl":n["tplurl"],"cloudformation:ChangeSetName":changes}})),
      stmt("ExecuteApprovedChangeSet","cloudformation:ExecuteChangeSet",n["stack"],O({"StringEquals":{"cloudformation:ChangeSetName":changes}})),
      stmt("DeleteExactStack","cloudformation:DeleteStack",n["stack"],P({"StringEqualsIfExists":{"cloudformation:RoleArn":n["cfrole"]}})),
      stmt("DeleteUnusedChangeSet","cloudformation:DeleteChangeSet",n["stack"],P({"StringEquals":{"cloudformation:ChangeSetName":changes}})),
      stmt("PassDeploymentOnly","iam:PassRole",n["cfrole"],N({"StringEquals":{"iam:PassedToService":"cloudformation.amazonaws.com"}})),
      stmt("ReadApiState","apigateway:GET",[n["api"],*collections,*children],P()),
      stmt("EnableExactEndpoint","apigateway:PATCH",n["api"],O({"Bool":{"apigateway:Request/DisableExecuteApiEndpoint":"false"}})),
      stmt("DisableExactEndpoint","apigateway:PATCH",n["api"],P({"Bool":{"apigateway:Request/DisableExecuteApiEndpoint":"true"}})),
      stmt("DeleteExactApi","apigateway:DELETE",n["api"],P()),
      stmt("GetExactArtifactTemplateVersion","s3:GetObjectVersion",n["tplarn"],O({"StringEquals":{"s3:VersionId":b["template_version"]}})),
      stmt("DeleteExactZipVersion","s3:DeleteObjectVersion",n["ziparn"],P({"StringEquals":{"s3:VersionId":b["zip_version"]}})),
      stmt("DeleteExactTemplateVersion","s3:DeleteObjectVersion",n["tplarn"],P({"StringEquals":{"s3:VersionId":b["template_version"]}})),
      stmt("InspectDedicatedBucket",["s3:ListBucketVersions","s3:ListBucket","s3:GetBucketLocation","s3:GetBucketVersioning"],n["bucket"],P()),
      stmt("DeleteDedicatedEmptyBucket","s3:DeleteBucket",n["bucket"],P()),
      stmt("WriteOneSecret","ssm:PutParameter",n["parameter"],O({"StringEqualsIfExists":{"ssm:Overwrite":"false","ssm:Policies":"false"}})),
      stmt("DeleteVerifySecret",["ssm:DeleteParameter","ssm:GetParameter"],n["parameter"],P()),
      stmt("EncryptOnlyThroughSsm","kms:Encrypt",f"arn:aws:kms:{REGION}:{a}:key/*",O({"StringEquals":{"kms:ViaService":f"ssm.{REGION}.amazonaws.com","kms:EncryptionContext:PARAMETER_ARN":n["parameter"]},"ForAnyValue:StringEquals":{"kms:ResourceAliases":"alias/aws/ssm"}})),
      stmt("DetachExactDeploymentPolicies","iam:DetachRolePolicy",n["cfrole"],N({"ArnEquals":{"iam:PolicyARN":list(n["deployment_policies"].values())}})),
      stmt("DeleteDeploymentRole","iam:DeleteRole",n["cfrole"],N()),
      stmt("ReadDeploymentCleanup",["iam:GetRole","iam:ListAttachedRolePolicies"],n["cfrole"],N()),
      stmt("ReadScopedAdminAttachments","iam:ListAttachedUserPolicies",b["admin_arn"],N()),
      stmt("DeleteUnattachedRuntimeBoundariesAndDeploymentPolicies","iam:DeletePolicy",boundaries+list(n["deployment_policies"].values()),N()),
      stmt("DetachOnlyOwnPilotGrants","iam:DetachUserPolicy",b["admin_arn"],N({"ArnEquals":{"iam:PolicyARN":list(n["grants"].values())}})),
    ]
    if b.get("pool_id"):
        pool=f"arn:aws:cognito-idp:{REGION}:{a}:userpool/{b['pool_id']}"
        op.extend([
          stmt("ReadDedicatedIdentity",["cognito-idp:DescribeUserPool","cognito-idp:ListUserPoolClients","cognito-idp:DescribeUserPoolClient","cognito-idp:ListResourceServers","cognito-idp:DescribeResourceServer","cognito-idp:ListUsers","cognito-idp:AdminGetUser","cognito-idp:ListCIMDPolicies","cognito-idp:DescribeCIMDPolicy"],pool,P()),
          stmt("ConfigureDedicatedIdentity",["cognito-idp:CreateUserPoolDomain","cognito-idp:CreateResourceServer","cognito-idp:CreateUserPoolClient","cognito-idp:UpdateUserPoolClient","cognito-idp:CreateManagedLoginBranding","cognito-idp:CreateCIMDPolicy","cognito-idp:AdminCreateUser","cognito-idp:AdminSetUserPassword"],pool,O()),
          stmt("DeleteDedicatedIdentity",["cognito-idp:AdminDisableUser","cognito-idp:AdminUserGlobalSignOut","cognito-idp:AdminDeleteUser","cognito-idp:DeleteCIMDPolicy","cognito-idp:DeleteManagedLoginBranding","cognito-idp:DeleteUserPoolClient","cognito-idp:DeleteResourceServer","cognito-idp:DeleteUserPoolDomain","cognito-idp:DeleteUserPool"],pool,P()),
        ])
    result={"dot-boundary":bounds["dot"],"bot-boundary":bounds["bot"],"deployment-trust":trust,
      "deployment-core":policy(cf[:11]),
      "deployment-iam-api":policy([v for v in cf[11:] if not v["Sid"].startswith("GetVersioned")]),
      "deployment-artifacts":policy([v for v in cf[11:] if v["Sid"].startswith("GetVersioned")])}
    groups={"operator-deploy":{"PreflightReadExactRole","CreateApprovedChangeSet","ExecuteApprovedChangeSet","PassDeploymentOnly","EnableExactEndpoint"},
            "operator-custody":{"GetExactArtifactTemplateVersion","DeleteExactZipVersion","DeleteExactTemplateVersion","InspectDedicatedBucket","DeleteDedicatedEmptyBucket","WriteOneSecret","DeleteVerifySecret","EncryptOnlyThroughSsm","ReadDeploymentCleanup","ReadScopedAdminAttachments"}}
    if b.get("pool_id"):
        groups["operator-identity"]={"ReadDedicatedIdentity","ConfigureDedicatedIdentity","DeleteDedicatedIdentity"}
    assigned=set().union(*groups.values())
    groups["operator-cleanup"]={v["Sid"] for v in op}-assigned
    for k,sids in groups.items(): result[k]=policy([v for v in op if v["Sid"] in sids])
    # Managed policy character limit (whitespace excluded), role trust <=2048.
    for k,value in result.items():
        limit=6144 if "trust" not in k else 2048
        require(len(json.dumps(value,separators=(",",":")))<=limit,"policy_too_large:"+k)
    return result

def write(path,value):
    path=Path(path); path.write_text(json.dumps(value,indent=2,sort_keys=True)+"\n",encoding="utf-8")

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--binding",type=Path,required=True)
    p.add_argument("--output-dir",type=Path,required=True)
    p.add_argument("--template-only",action="store_true")
    args=p.parse_args()
    b=json.loads(args.binding.read_text(encoding="utf-8"))
    args.output_dir.mkdir(parents=True,exist_ok=True)
    if args.template_only:
        write(args.output_dir/"deployment-template.json",render_template(json.loads((ROOT/"template.json").read_text()),b))
    else:
        for name,data in make_policies(b,json.loads((ROOT/"iam-boundaries.json").read_text())).items():
            write(args.output_dir/(name+".json"),data)

if __name__=="__main__":main()
