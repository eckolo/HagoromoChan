"""Pure candidate CI service-role documents. No AWS calls, no IAM writes.
The owner must verify actual service context and permissions before creation.
"""
from __future__ import annotations
import argparse
import json
import re

REPO = "eckolo/HagoromoChan"
REGION = "ap-northeast-1"

def statement(actions, resource, condition=None):
    result={"Effect":"Allow","Action":sorted(actions),"Resource":resource}
    if condition: result["Condition"]=condition
    return result

def doc(*statements):
    return {"Version":"2012-10-17","Statement":list(statements)}

def trust(service, account, source):
    return doc({"Effect":"Allow","Principal":{"Service":service},
                "Action":"sts:AssumeRole",
                "Condition":{"StringEquals":{"aws:SourceAccount":account},
                             "ArnEquals":{"aws:SourceArn":source}}})

def render(account, name, connection_id, prefix):
    if not re.fullmatch(r"[0-9]{12}", account) or not re.fullmatch(r"assistant-bridge-ci-[a-f0-9]{10}",name):
        raise ValueError("invalid CI binding")
    if not re.fullmatch(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",connection_id) or prefix not in ("codeconnections","codestar-connections"):
        raise ValueError("invalid owner-verified connection binding")
    bucket=f"arn:aws:s3:::{name}-{account}-{REGION}"
    project=f"arn:aws:codebuild:{REGION}:{account}:project/{name}-build"
    build=f"arn:aws:codebuild:{REGION}:{account}:build/{name}-build:*"
    pipeline=f"arn:aws:codepipeline:{REGION}:{account}:{name}"
    connection=f"arn:aws:{prefix}:{REGION}:{account}:connection/{connection_id}"
    group=f"arn:aws:logs:{REGION}:{account}:log-group:/aws/codebuild/{name}-build"
    own={"StringEquals":{"aws:ResourceAccount":account}}
    bucket_read=statement(("s3:GetBucketLocation","s3:GetBucketVersioning","s3:GetBucketAcl"),bucket,own)
    objects=statement(("s3:GetObject","s3:GetObjectVersion","s3:PutObject"),bucket+"/*",own)
    logs=statement(("logs:CreateLogStream","logs:PutLogEvents"),group+":log-stream:*")
    src=tuple(statement((service+":UseConnection",),connection,{"StringEquals":{service+":FullRepositoryId":REPO}})
              for service in ("codeconnections","codestar-connections"))
    build_access=statement(("codebuild:StartBuild",),project)
    status=statement(("codebuild:BatchGetBuilds",),[project,build])
    # Distinct policies cannot be moved or used as general service roles.
    # Every non-listed AWS action is explicitly denied in each candidate
    # boundary; provider requirements must be measured, never relaxed blindly.
    pipeline_all=doc(bucket_read,objects,*src,build_access,status)
    build_all=doc(bucket_read,objects,logs)
    def ceiling(policy):
        actions=sorted({a for st in policy["Statement"] for a in st["Action"]})
        # Explicit out-of-scope resource denies guard alternative resource grants.
        resources={}
        for st in policy["Statement"]:
            for a in st["Action"]:
                v=st["Resource"]
                resources.setdefault(a,set()).update(v if isinstance(v,list) else [v])
        outside=[{"Effect":"Deny","Action":[a],"NotResource":sorted(v)} for a,v in sorted(resources.items())]
        # Missing/wrong repository on UseConnection is not allowed.
        for st in policy["Statement"]:
            for a in st["Action"]:
                if a.endswith(":UseConnection"):
                    key=a.split(":")[0]+":FullRepositoryId"
                    outside.append({"Effect":"Deny","Action":[a],"Resource":connection,
                                    "Condition":{"StringNotEquals":{key:REPO}}})
        s3_actions=sorted(a for a in actions if a.startswith("s3:"))
        outside.append({"Effect":"Deny","Action":s3_actions,"Resource":[bucket,bucket+"/*"],
                        "Condition":{"StringNotEquals":{"aws:ResourceAccount":account}}})
        return doc(*policy["Statement"],{"Effect":"Deny","NotAction":actions,"Resource":"*"},*outside)
    return {"state":"candidate_only","aws_action_authorized":False,
            "pipeline":{"role_name":name+"-pipeline","trust":trust("codepipeline.amazonaws.com",account,pipeline),"policy":pipeline_all,"boundary":ceiling(pipeline_all)},
            "build":{"role_name":name+"-build","trust":trust("codebuild.amazonaws.com",account,project),"policy":build_all,"boundary":ceiling(build_all)}}

if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--account",required=True)
    p.add_argument("--name",required=True)
    p.add_argument("--connection-id",required=True)
    p.add_argument("--connection-prefix",choices=["codeconnections","codestar-connections"],default="codeconnections")
    a=p.parse_args()
    print(json.dumps(render(a.account,a.name,a.connection_id,a.connection_prefix),indent=2))
