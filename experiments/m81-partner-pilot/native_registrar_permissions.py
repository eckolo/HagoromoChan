"""Offline exact per-registration scope and immutable boundary candidate.

The trusted registrar runner is independent of build/source code. This file
never creates or assumes a role, installs a policy, or authorizes real AWS I/O.
"""
from __future__ import annotations
import json
import re
import datetime as dt

import native_registrar as r

PIPE = ["codepipeline:GetPipelineExecution", "codepipeline:ListActionExecutions"]
BUILD = ["codebuild:BatchGetBuilds"]
LIST = ["s3:ListBucketVersions"]
BUCKET = ["s3:GetBucketVersioning"]
READ = ["s3:GetObjectVersion"]
WRITE = ["s3:PutObject"]
ACTIONS = PIPE + BUILD + LIST + BUCKET + READ + WRITE
MAX_POLICY = 6144
MAX_WINDOW = 900


def arn(bucket, key=None):
    return "arn:aws:s3:::" + bucket + ("/" + key if key else "")


def doc(statements):
    d = {"Version": "2012-10-17", "Statement": statements}
    r.need(len(json.dumps(d, separators=(",", ":"), ensure_ascii=True)) <= MAX_POLICY,
           "managed_policy_size")
    return d


def allow(action, resources, condition):
    st={"Effect":"Allow","Action":action,"Resource":resources}
    if condition:st["Condition"]=condition
    return st


def deny(action, resources="*", condition=None, *, outside=False, other_actions=False):
    out = {"Effect":"Deny", "NotAction" if other_actions else "Action":action,
           "NotResource" if outside else "Resource":resources}
    if condition:
        out["Condition"] = condition
    return out


def timestamp(epoch):
    return dt.datetime.fromtimestamp(epoch,dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def window(start, end, pilot_start, pilot_end, now):
    r.need(all(type(x) is int for x in (start,end,pilot_start,pilot_end,now)) and
           0 < pilot_start <= start <= now < end <= pilot_end <= 2147483647 and
           end-start <= MAX_WINDOW and pilot_end-pilot_start <= 7*86400,
           "registration_window")
    return timestamp(start), timestamp(end)


def scope(review, observation):
    r.need(type(observation) is dict and set(observation) == {
        "source_action_id","build_action_id","build_id","source_key","candidate_key"}, "provider_observation_fields")
    r.need(r.uuid_id(observation["source_action_id"]) and r.uuid_id(observation["build_action_id"])
           and observation["source_action_id"] != observation["build_action_id"], "action_ids")
    build = observation["build_id"]
    r.need(type(build) is str and build.startswith(review.project + ":")
           and r.uuid_id(build.removeprefix(review.project + ":")), "build_id")
    keys = [observation["source_key"],observation["candidate_key"]]
    for key in keys:
        r.need(r.matches(key,re.escape(review.pipeline)+r"/[A-Za-z0-9_./=-]{1,500}") and
               all(x not in ("", ".", "..") for x in key.split("/")), "exact_ci_key")
    r.need(keys[0] != keys[1], "artifact_alias")
    return {"pipeline":f"arn:aws:codepipeline:{r.REGION}:{review.account}:{review.pipeline}",
            # AWS authorization reference: BatchGetBuilds uses the project ARN.
            "project":f"arn:aws:codebuild:{r.REGION}:{review.account}:project/{review.project}",
            "ci_bucket":arn(review.ci_bucket),
            "release_bucket":arn(review.release_bucket),
            "source":arn(review.ci_bucket,keys[0]),"candidate":arn(review.ci_bucket,keys[1]),
            "release_key":"assistant-bridge/"+review.artifact_sha256+".zip",
            "release":arn(review.release_bucket,"assistant-bridge/"+review.artifact_sha256+".zip")}


def outer_ceiling(review, *, pilot_start, pilot_end):
    """Fixed pilot ceiling; independent of Git revision, object VersionIds, and run."""
    r.need(type(pilot_start) is int and type(pilot_end) is int and 0 < pilot_start < pilot_end <= 2147483647
           and pilot_end-pilot_start <= 7*86400,"pilot_window")
    t0,t1=timestamp(pilot_start),timestamp(pilot_end)
    pipeline=f"arn:aws:codepipeline:{r.REGION}:{review.account}:{review.pipeline}"
    project=f"arn:aws:codebuild:{r.REGION}:{review.account}:project/{review.project}"
    bc,br=arn(review.ci_bucket),arn(review.release_bucket)
    cp=review.pipeline+"/*"; rp="assistant-bridge/"+"?"*64+".zip"
    objects=[arn(review.ci_bucket,cp),arn(review.release_bucket,rp)]
    release=objects[1]
    return doc([allow(PIPE,pipeline,None),allow(BUILD,project,None),allow(BUCKET+LIST,[bc,br],None),
        allow(READ,objects,None),allow(WRITE,release,None),
        deny(ACTIONS,other_actions=True),deny(PIPE,pipeline,outside=True),deny(BUILD,project,outside=True),
        deny(BUCKET+LIST,[bc,br],outside=True),deny(READ,objects,outside=True),deny(WRITE,release,outside=True),
        deny("*",condition={"StringNotEqualsIfExists":{"aws:RequestedRegion":r.REGION}}),
        deny("*",condition={"Null":{"aws:CurrentTime":"true"}}),
        deny("*",condition={"DateLessThan":{"aws:CurrentTime":t0}}),
        deny("*",condition={"DateGreaterThanEquals":{"aws:CurrentTime":t1}}),
        deny(LIST+BUCKET+READ+WRITE,condition={"StringNotEqualsIfExists":{"s3:ResourceAccount":review.account}}),
        deny(LIST+BUCKET+READ+WRITE,condition={"BoolIfExists":{"aws:SecureTransport":"false"}}),
        deny(LIST,bc,{"StringNotLikeIfExists":{"s3:prefix":cp}}),
        deny(LIST,br,{"StringNotLikeIfExists":{"s3:prefix":rp}}),
        deny(WRITE,release,{"StringNotEqualsIfExists":{"s3:if-none-match":"*"}}),
        deny(WRITE,release,{"Null":{"s3:x-amz-copy-source":"false"}})])

def render(review, observation, *, start, end, pilot_start, pilot_end, now):
    """Exact binding generated only from independently reviewed provider data.

    No wildcards for artifact resources, no IAM, no deploy/execution rights.
    The returned exact identity binding and separately fixed outer boundary
    explicitly deny other actions/scope. Provider context-key and
    resource policy behavior still require actual authorized tests.
    """
    t0,t1=window(start,end,pilot_start,pilot_end,now)
    n=scope(review,observation)
    trusted_runner=f"arn:aws:iam::{review.account}:role/assistant-bridge/{review.pipeline}-registrar-runner"
    session_name="reg-"+review.execution_id
    role_name=review.pipeline+"-registrar"
    # Trusted runner alone may assume the role, not the CI execution role.
    # STS session duration request is 900 s; the absolute window is enforced
    # in every permission and explicit deny, independent of the STS token.
    trust={"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"sts:AssumeRole",
        "Principal":{"AWS":trusted_runner},
        "Condition":{"ArnEquals":{"aws:PrincipalArn":trusted_runner},
                     "StringLike":{"sts:RoleSessionName":"reg-*"},
                     "DateGreaterThanEquals":{"aws:CurrentTime":timestamp(pilot_start)},
                     "DateLessThan":{"aws:CurrentTime":timestamp(pilot_end)}}}]}
    bucket=[n["ci_bucket"],n["release_bucket"]]
    files=[n["source"],n["candidate"],n["release"]]
    ci_keys=[observation["source_key"],observation["candidate_key"]]
    # All shared and per-operation restrictions are the explicit-deny
    # statements below. Deliberately avoid repeating the exact long keys and
    # conditions in each Allow; no permissive grants-only policy is emitted.
    # The newly registered VersionId is unknown until PUT, so release read
    # is limited to the exact digest key and versioned API only.
    grants=[allow(PIPE,n["pipeline"],None),allow(BUILD,n["project"],None),
            allow(BUCKET+LIST,bucket,None),allow(READ,files,None),
            allow(WRITE,n["release"],None)]
    denied=[
        deny(ACTIONS,other_actions=True),
        deny(PIPE,n["pipeline"],outside=True),deny(BUILD,n["project"],outside=True),
        deny(BUCKET+LIST,bucket,outside=True),deny(READ,files,outside=True),deny(WRITE,n["release"],outside=True),
        deny("*",condition={"StringNotEqualsIfExists":{"aws:RequestedRegion":r.REGION}}),
        deny("*",condition={"Null":{"aws:CurrentTime":"true"}}),
        deny("*",condition={"DateLessThan":{"aws:CurrentTime":t0}}),
        deny("*",condition={"DateGreaterThanEquals":{"aws:CurrentTime":t1}}),
        deny(LIST+BUCKET+READ+WRITE,condition={"StringNotEqualsIfExists":{"s3:ResourceAccount":review.account}}),
        deny(LIST+BUCKET+READ+WRITE,condition={"BoolIfExists":{"aws:SecureTransport":"false"}}),
        deny(LIST,n["ci_bucket"],{"StringNotEqualsIfExists":{"s3:prefix":ci_keys}}),
        deny(LIST,n["release_bucket"],{"StringNotEqualsIfExists":{"s3:prefix":n["release_key"]}}),
        deny(READ,n["source"],{"StringNotEqualsIfExists":{"s3:versionid":review.source_version}}),
        deny(READ,n["candidate"],{"StringNotEqualsIfExists":{"s3:versionid":review.candidate_version}}),
        deny(WRITE,n["release"],{"StringNotEqualsIfExists":{"s3:if-none-match":"*"}}),
        deny(WRITE,n["release"],{"Null":{"s3:x-amz-copy-source":"false"}}),
    ]
    # Exact identity binding is rotated by a separate approval authority,
    # while the independent pilot boundary/trust stay fixed. Neither alone
    # is the authorized configuration. Explicit denies in both limit grants
    # that might otherwise be introduced via resource policies.
    policy=doc(grants+denied)
    boundary=outer_ceiling(review,pilot_start=pilot_start,pilot_end=pilot_end)
    return {"state":"offline_scope_only","aws_action_authorized":False,
            "review_hash":review.review_hash,"role_name":role_name,"trusted_runner_arn":trusted_runner,
            "session_name":session_name,"session_duration_seconds":MAX_WINDOW,
            "starts_at":t0,"expires_at":t1,"trust":trust,"policy":policy,"boundary":boundary,
            "expected_source_action_id":observation["source_action_id"],
            "expected_build_action_id":observation["build_action_id"],"expected_build_id":observation["build_id"],
            "scope":n,"remaining_gates":["trusted_runner_provenance_and_binding",
             "independent_owner_approved_binding_and_immutable_boundary", "bucket_owner_policy_and_versioning",
             "actual_IAM_condition_evaluation_and_expiry", "single_attempt_ledger_and_retry_disabled",
             "separate_template_and_deploy_review"]}


def render_observer(account, pipeline_name, *, pilot_start, pilot_end):
    """Static pre-registration observer, not a build initiator or artifact reader."""
    r.need(r.matches(account,r"[0-9]{12}") and
           r.matches(pipeline_name,r"assistant-bridge-ci-[0-9a-f]{10}"),"observer_identity")
    r.need(type(pilot_start) is int and type(pilot_end) is int and
           0 < pilot_start < pilot_end <= 2147483647 and pilot_end-pilot_start <= 7*86400,"pilot_window")
    t0,t1=timestamp(pilot_start),timestamp(pilot_end)
    name=pipeline_name+"-registrar-observer"
    runner=f"arn:aws:iam::{account}:role/assistant-bridge/{pipeline_name}-registrar-runner"
    ci=arn(f"{pipeline_name}-{account}-{r.REGION}")
    pipe=f"arn:aws:codepipeline:{r.REGION}:{account}:{pipeline_name}"
    project=f"arn:aws:codebuild:{r.REGION}:{account}:project/{pipeline_name}-build"
    actions=PIPE+BUILD+LIST+BUCKET
    pol=doc([allow(PIPE,pipe,None),allow(BUILD,project,None),allow(LIST+BUCKET,ci,None),
        deny(actions,other_actions=True),deny(PIPE,pipe,outside=True),deny(BUILD,project,outside=True),
        deny(LIST+BUCKET,ci,outside=True),deny(LIST,ci,{"StringNotLikeIfExists":{"s3:prefix":pipeline_name+"/*"}}),
        deny("*",condition={"StringNotEqualsIfExists":{"aws:RequestedRegion":r.REGION}}),
        deny("*",condition={"Null":{"aws:CurrentTime":"true"}}),
        deny("*",condition={"DateLessThan":{"aws:CurrentTime":t0}}),
        deny("*",condition={"DateGreaterThanEquals":{"aws:CurrentTime":t1}}),
        deny(LIST+BUCKET,condition={"StringNotEqualsIfExists":{"s3:ResourceAccount":account}}),
        deny(LIST+BUCKET,condition={"BoolIfExists":{"aws:SecureTransport":"false"}})])
    trust={"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"sts:AssumeRole",
        "Principal":{"AWS":runner},"Condition":{"ArnEquals":{"aws:PrincipalArn":runner},
        "StringLike":{"sts:RoleSessionName":"obs-*"},"DateGreaterThanEquals":{"aws:CurrentTime":t0},
        "DateLessThan":{"aws:CurrentTime":t1}}}]}
    return {"state":"offline_observer_only","aws_action_authorized":False,"role_name":name,
            "trusted_runner_arn":runner,"trust":trust,"policy":pol,"boundary":pol}
