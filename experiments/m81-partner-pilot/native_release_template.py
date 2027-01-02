"""Offline-tested exact code-only template staging adapter.

It never creates a changeset, updates IAM, deploys, opens an endpoint, or
decides approval. Real clients, separate scope/permissions and explicit
authorization are required before using the one-write entry point.
"""
from __future__ import annotations
import json
import copy
import base64
import hashlib

import native_ci as ci
import native_registrar as registrar
import bootstrap_policy as pilot
import release_authority as release

MAX_TEMPLATE = 1024 * 1024
CODE = {"S3Bucket":{"Ref":"ArtifactBucket"},"S3Key":{"Ref":"ArtifactKey"},
        "S3ObjectVersion":{"Ref":"ArtifactVersion"}}
FUNCTIONS = ("BotFunction", "DotFunction")
VARIABLES = ("ArtifactKey","ArtifactVersion")


def content(obj):
    # Exact same bytes as bootstrap_policy.write, not a new serialization.
    return (json.dumps(obj,indent=2,sort_keys=True)+"\n").encode("utf-8")


def references(obj, prefix=()):
    """Locate each dynamic version/key reference; do not permit other uses."""
    if type(obj) is dict:
        for k,v in obj.items():
            yield from references(v,prefix+(k,))
    elif type(obj) is list:
        for i,v in enumerate(obj):
            yield from references(v,prefix+(i,))
    elif type(obj) is str:
        for name in VARIABLES:
            if obj==name or "${"+name+"}" in obj:
                yield (prefix,name)


def code_template_shape(source):
    release.need(type(source) is dict and type(source.get("Resources")) is dict,"template_shape")
    resources=source["Resources"]
    for name in FUNCTIONS:
        r=resources.get(name,{})
        release.need(r.get("Type")=="AWS::Lambda::Function" and r.get("Properties",{}).get("Code")==CODE,
                     "exact_function_code_shape")
    expected={(("Resources",f,"Properties","Code",part,"Ref"),name)
        for f in FUNCTIONS for part,name in (("S3Key","ArtifactKey"),("S3ObjectVersion","ArtifactVersion"))}
    release.need(set(references(source))==expected,"artifact_parameter_use_outside_two_code_properties")


def only_code_bindings(previous, next_template):
    # Compare the entire rendered JSON structure, not just Lambda snippets.
    # Only the AllowedValues of two pre-existing parameters may change.
    before=copy.deepcopy(previous)
    after=copy.deepcopy(next_template)
    for name in VARIABLES:
        for obj in (before,after):
            param=obj["Parameters"][name]
            values=param.pop("AllowedValues")
            release.need(type(values) is list and len(values)==1 and type(values[0]) is str,
                         "exact_artifact_parameter")
    release.need(before==after,"structural_IaC_change_requires_separate_review")
    code_template_shape(previous);code_template_shape(next_template)


def read_exact(s3,scope,key,version,expected_hash,limit):
    b,a=scope["bucket"],scope["account"]
    registrar.exact_single_version(s3,b,key,a,version)
    raw=registrar.read_version(s3,b,key,a,version,limit)
    release.need(ci.sha256(raw)==expected_hash,"artifact_readback_digest")
    registrar.exact_single_version(s3,b,key,a,version)
    return raw


def registered_zip(review, registration, scope):
    release.need(type(registration) is dict and registration.get("state")=="registered_artifact_only"
         and registration.get("deployment_authorized") is False
         and registration.get("requires_template_and_separate_release_review") is True
         and registration.get("review_hash")==review.review_hash
         and registration.get("git_commit")==review.git_commit and registration.get("zip_sha256")==review.artifact_sha256
         and registration.get("artifact_sha256")==review.artifact_sha256
         and registration.get("release_bucket")==scope["bucket"]==review.release_bucket
         and review.account==scope["account"]
         and registration.get("release_key")=="assistant-bridge/"+review.artifact_sha256+".zip"
         and registrar.opaque_version(registration.get("zip_version")),"registered_zip_binding")
    return {"git_commit":review.git_commit,"zip_sha256":review.artifact_sha256,
            "zip_version":registration["zip_version"]}


def prepare(s3,scope,previous,review,registration,source_template_bytes,*,now):
    """Read-only: reconstruct exact prior template and the next bound bytes.

    Independent review includes the verified Git inventory and prior release
    ledger. A build's own candidate hash or caller booleans are not proof.
    """
    release.binding(scope,previous)
    release.need(type(now) is int and scope["start"]<=now<scope["end"],"outside_pilot")
    candidate=registered_zip(review,registration,scope)
    release.need(candidate["git_commit"]!=previous["git_commit"],"same_git_commit")
    release.need(candidate["zip_sha256"]!=previous["zip_sha256"],"unchanged_code_no_update")
    release.need(type(source_template_bytes) is bytes and 0<len(source_template_bytes)<=MAX_TEMPLATE
             and ci.sha256(source_template_bytes)==review.source_sha256["template.json"],
             "independent_git_template_digest")
    source=registrar.json_unique(source_template_bytes)
    code_template_shape(source)
    registrar.versioning(s3,scope["bucket"],scope["account"])
    prior=pilot.names(release.binding(scope,previous))
    old_raw=read_exact(s3,scope,prior["tplkey"],previous["template_version"],previous["template_sha256"],MAX_TEMPLATE)
    old=registrar.json_unique(old_raw)
    release.need(old_raw==content(pilot.render_template(source,release.binding(scope,previous))),
                 "previous_template_not_same_structural_source")
    # Rollback input and verified candidate bytes are both real versioned GETs.
    read_exact(s3,scope,prior["zipkey"],previous["zip_version"],previous["zip_sha256"],registrar.MAX_OUTER)
    read_exact(s3,scope,"assistant-bridge/"+candidate["zip_sha256"]+".zip",candidate["zip_version"],
               candidate["zip_sha256"],registrar.MAX_OUTER)
    binding={**scope,**{k:v for k,v in candidate.items() if k!="git_commit"}}
    new=pilot.render_template(source,binding)
    only_code_bindings(old,new)
    b=content(new)
    release.need(len(b)<=MAX_TEMPLATE,"bound_template_size")
    sha=ci.sha256(b)
    release.need(sha!=previous["template_sha256"],"template_not_changed")
    plan={"state":"template_candidate_verified_only","aws_action_authorized":False,
          "scope_hash":release.canonical_hash(scope),"previous_release_hash":release.canonical_hash(previous),
          "review_hash":review.review_hash,"source_template_sha256":ci.sha256(source_template_bytes),
          "candidate":{**candidate,"template_sha256":sha},"template_key":"assistant-bridge/"+sha+".json",
          "template_bytes":len(b),"only_code_parameters":list(VARIABLES),
          "requires_separate_template_registration_and_deploy_review":True}
    return b,plan


def register_once(s3,scope,previous,review,registration,source_template_bytes,*,now,approved_plan_hash):
    """Single conditional write after independent authorization, not deploy.

    Templates are staged by a separate scope/role, never by the ZIP registrar
    role which explicitly denies JSON writes. The caller must enforce a
    single-attempt durable ledger and disable SDK write retries.
    """
    raw,plan=prepare(s3,scope,previous,review,registration,source_template_bytes,now=now)
    release.need(approved_plan_hash==release.canonical_hash(plan),"template_plan_not_approved")
    key=plan["template_key"];b,a=scope["bucket"],scope["account"]
    registrar.versioning(s3,b,a)
    release.need(not registrar.versions(s3,b,key,a),"template_key_already_has_history")
    checksum=base64.b64encode(hashlib.sha256(raw).digest()).decode()
    response=s3.put_object(Bucket=b,Key=key,Body=raw,ExpectedBucketOwner=a,
        IfNoneMatch="*",ChecksumSHA256=checksum,ContentType="application/json")
    ver=response.get("VersionId")
    release.need(registrar.opaque_version(ver) and response.get("ChecksumSHA256")==checksum,
                 "template_registration_result_unknown")
    stored=read_exact(s3,scope,key,ver,plan["candidate"]["template_sha256"],MAX_TEMPLATE)
    release.need(stored==raw,"template_registration_readback")
    complete={**plan["candidate"],"template_version":ver}
    release.binding(scope,complete)
    return {**plan,"state":"template_and_zip_registered_only","candidate":complete,
            "release_hash":release.canonical_hash(complete),"requires_separate_changeset_review_and_approval":True}
