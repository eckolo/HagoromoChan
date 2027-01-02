"""Offline release plan for the dedicated AssistantBridge pilot.

NOT an AWS deployment, policy installer, or authorization decision. Inputs are
private, independently verified observations; this module never fetches them.
Candidate policy documents must NOT be attached until the remaining immutable
operator/deployment/resource boundaries and real authorization tests pass.
"""
from __future__ import annotations

import copy
import hashlib
import json
import re

import bootstrap_policy as pilot

SCOPE = {"account","stack","api_id","bucket","start","end","admin_arn","pool_id"}
RELEASE = {"git_commit","zip_sha256","zip_version","template_sha256","template_version"}
POLICY_KEYS = ("operator-release-binding", "deployment-release-binding")
LIMIT = 6144

def need(ok, why):
    if not ok:
        raise ValueError(why)

def exact(obj, keys, why):
    need(type(obj) is dict and set(obj)==set(keys), why)

def canonical_hash(obj):
    return hashlib.sha256(json.dumps(obj,sort_keys=True,separators=(",",":"),
                                     ensure_ascii=True).encode("ascii")).hexdigest()

def binding(scope, release):
    exact(scope,SCOPE,"scope_fields")
    exact(release,RELEASE,"release_fields")
    need(pilot.match(release["git_commit"],r"[0-9a-f]{40}"),"git_commit")
    need(release["git_commit"]!="0"*40,"git_commit")
    b={**scope,**{k:v for k,v in release.items() if k!="git_commit"}}
    pilot.validate(b)
    for k in ("zip_sha256","template_sha256"):
        need(b[k]!="0"*64,"zero_digest")
    # A version string is opaque; the shared validation deliberately accepts
    # only the known safe subset. Never decode it or accept an unversioned URL.
    return b

def policy_arns(scope):
    path=f"arn:aws:iam::{scope['account']}:policy/assistant-bridge/{scope['stack']}-"
    return {k:path+k for k in POLICY_KEYS}

def rotation_role_arn(scope):
    # Never reuse the initial fixed one-version role; its provisioning and
    # cleanup permissions are broader than a normal code release requires.
    return f"arn:aws:iam::{scope['account']}:role/assistant-bridge/{scope['stack']}-deployment-rotation"

def phases(scope, release):
    # Full SHA and template digest within a deterministic bounded name. A new
    # approval must separately check no existing change set with any name.
    marker=canonical_hash(release)[:24]
    return [scope["stack"]+"-"+marker+"-code"]

def deadline(scope):
    return pilot.iso(scope["end"])

def condition(scope, *, mfa=False, extra=None, region=False):
    c=pilot.cond(deadline(scope),region=region,mfa=mfa,extra=extra)
    c["DateGreaterThanEquals"]={"aws:CurrentTime":pilot.iso(scope["start"])}
    return c

def checked_policy(statements):
    result=pilot.policy(statements)
    need(len(json.dumps(result,separators=(",",":")))<=LIMIT,"managed_policy_limit")
    return result

def render_release(scope, release):
    """Only the two version-specific identity-policy fragments.

    Existing invariant permissions and cleanup require separate immutable
    ceilings and exact cleanup policies. Do not attach these in isolation.
    No old-version execute grant, wildcard key or current-version read.
    """
    n=pilot.names(binding(scope,release))
    names=phases(scope,release)
    def op(extra):
        return condition(scope,mfa=True,region=True,extra=extra)
    def cf(extra):
        return condition(scope,extra=extra,region=True)
    return {
        POLICY_KEYS[0]:checked_policy([
            pilot.stmt("CreateExactReleaseChangeSet","cloudformation:CreateChangeSet",n["stack"],
                op({"StringEquals":{"cloudformation:RoleArn":rotation_role_arn(scope),
                     "cloudformation:TemplateUrl":n["tplurl"],
                     "cloudformation:ChangeSetName":names}})),
            # Execution is name-correlated, not byte-correlated by IAM. A
            # reviewed exact ID and no pending old changeset are still required.
            pilot.stmt("ExecuteReleasePhase","cloudformation:ExecuteChangeSet",n["stack"],
                op({"StringEquals":{"cloudformation:ChangeSetName":names}})),
            pilot.stmt("ReadExactTemplate","s3:GetObjectVersion",n["tplarn"],
                op({"StringEquals":{"s3:VersionId":release["template_version"]}})),
        ]),
        POLICY_KEYS[1]:checked_policy([
            pilot.stmt("ReadExactZip","s3:GetObjectVersion",n["ziparn"],
                cf({"StringEquals":{"s3:VersionId":release["zip_version"]}})),
            pilot.stmt("ReadExactTemplate","s3:GetObjectVersion",n["tplarn"],
                cf({"StringEquals":{"s3:VersionId":release["template_version"]}})),
        ])
    }

def render_transition(scope, previous, candidate):
    """Version transition, including exact read-only provider rollback inputs.

    The *operator* may create/execute only the new approved change-set names.
    CFN may require previous ZIP/template bytes during its own rollback.
    No old change-set or auto rollback instruction is emitted. After actual
    closed verified success, a separate reviewed policy revision may settle
    to the new-only document. Never delete old objects automatically.
    """
    new=render_release(scope,candidate)
    old=render_release(scope,previous)
    rnames=POLICY_KEYS[1]
    prior=old[rnames]["Statement"]
    current=new[rnames]["Statement"]
    for item in prior:
        if any(x["Action"]==item["Action"] and x["Resource"]==item["Resource"] and
               x["Condition"]==item["Condition"] for x in current):
            continue
        retained=copy.deepcopy(item)
        retained["Sid"]="RollbackOnly"+item["Sid"]
        current.append(retained)
    new[rnames]=checked_policy(current)
    return new

def deny(sid, action=None, resource=None, *, not_action=None, not_resource=None, cond=None):
    s={"Sid":sid,"Effect":"Deny"}
    s["Action" if action is not None else "NotAction"]=action if action is not None else not_action
    s["Resource" if resource is not None else "NotResource"]=resource if resource is not None else not_resource
    if cond:
        s["Condition"]=cond
    return s

def approver_candidate(scope, release):
    """Immutable-ceiling candidate for a *separate* MFA release approver.

    Mutable binding policy ARNs are exact; the ceiling cannot be one of them.
    This does NOT constrain the contents of a CreatePolicyVersion call.
    The S3 prefix is an outer limit, not a content hash validator.
    """
    n=pilot.names(binding(scope,release))
    arns=list(policy_arns(scope).values())
    obj=[n["bucket"]+"/assistant-bridge/*.zip",n["bucket"]+"/assistant-bridge/*.json"]
    iam=["iam:GetPolicy","iam:GetPolicyVersion","iam:ListPolicyVersions",
         "iam:CreatePolicyVersion","iam:SetDefaultPolicyVersion"]
    read=["s3:GetObjectVersion"]
    bucket=["s3:ListBucketVersions","s3:GetBucketLocation","s3:GetBucketVersioning"]
    put=["s3:PutObject"]
    actions=iam+read+bucket+put
    def allow(sid,act,res,*,extra=None,regional=False):
        if regional:
            extra=copy.deepcopy(extra or {})
            extra.setdefault("StringEquals",{})["s3:ResourceAccount"]=scope["account"]
        return pilot.stmt(sid,act,res,condition(scope,mfa=True,region=regional,extra=extra))
    return checked_policy([
        allow("ExactBindingPolicies",iam,arns),
        allow("ReadDedicatedArtifactVersions",read,obj,regional=True),
        allow("ReadDedicatedBucketVersionState",bucket,n["bucket"],regional=True),
        allow("CreateOnlyArtifact",put,obj,regional=True,
              extra={"StringEquals":{"s3:if-none-match":"*"},"Null":{"s3:x-amz-copy-source":"true"}}),
        deny("DenyOtherActions",not_action=actions,resource="*"),
        deny("DenyOtherPolicies",iam,not_resource=arns),
        deny("DenyOtherArtifacts",read+put,not_resource=obj),
        deny("DenyOtherBuckets",bucket,not_resource=n["bucket"]),
        deny("DenyWithoutMfa","*","*",cond={"BoolIfExists":{"aws:MultiFactorAuthPresent":"false"}}),
        deny("DenyMissingTime","*","*",cond={"Null":{"aws:CurrentTime":"true"}}),
        deny("DenyBeforeStart","*","*",cond={"DateLessThan":{"aws:CurrentTime":pilot.iso(scope["start"])}}),
        deny("DenyAfterEnd","*","*",cond={"DateGreaterThanEquals":{"aws:CurrentTime":deadline(scope)}}),
        deny("DenyOtherBucketOwner",read+put+bucket,"*",
             cond={"StringNotEqualsIfExists":{"s3:ResourceAccount":scope["account"]}}),
        deny("DenyOtherRegion",read+put+bucket,"*",
             cond={"StringNotEqualsIfExists":{"aws:RequestedRegion":pilot.REGION}}),
        deny("DenyOverwrite",put,"*",cond={"StringNotEqualsIfExists":{"s3:if-none-match":"*"}}),
        deny("DenyCopy",put,"*",cond={"Null":{"s3:x-amz-copy-source":"false"}}),
    ])

def observe_policy_versions(observed, expected):
    exact(observed,{"arn","default","versions","default_document"},"policy_inventory_fields")
    need(observed["arn"]==expected["arn"],"policy_arn")
    versions=observed["versions"]
    need(type(versions) is list and 1<=len(versions)<=5,"policy_versions")
    ids=[]
    defaults=[]
    for row in versions:
        exact(row,{"id","default"},"policy_version_fields")
        need(pilot.match(row["id"],r"v[1-9][0-9]{0,8}") and type(row["default"]) is bool,
             "policy_version_format")
        ids.append(row["id"])
        if row["default"]:
            defaults.append(row["id"])
    need(len(set(ids))==len(ids) and defaults==[observed["default"]],"policy_default_unknown")
    need(observed["default_document"]==expected["document"],"policy_document_drift")
    need(len(versions)+expected.get("required_slots",1)<=5,"policy_version_slots_exhausted")
    return observed["default"]

def plan_rotation(scope, previous, candidate, observed, *, now):
    """Fail-closed offline review plan; no AWS calls and no automatic rollback.

    The observed booleans are a schema for future provider evidence, not proof
    of those facts. Unknown/missing are rejected. Never use this as the final
    apply gate or to replace the actual AWS readbacks.
    """
    b0=binding(scope,previous)
    b1=binding(scope,candidate)
    need(type(now) is int and scope["start"]<=now<scope["end"],"outside_pilot")
    need(previous["git_commit"]!=candidate["git_commit"],"same_git_commit")
    need(previous["template_sha256"]!=candidate["template_sha256"],"same_template_digest")
    # Content-addressed create-only storage: an identical ZIP must resolve to
    # exactly the previous version. A different key is independently read back.
    if b0["zip_sha256"]==b1["zip_sha256"]:
        need(b0["zip_version"]==b1["zip_version"],"same_zip_different_version")
    need(set(phases(scope,previous)).isdisjoint(phases(scope,candidate)),"phase_collision")
    exact(observed,{"scope_hash","previous_release_hash","candidate_release_hash","endpoint_closed",
                    "dispatch_disabled","pending_changesets_empty","inflight_empty",
                    "sentinel_preserved","artifacts_readback_verified","no_uncertain_operations",
                    "policies"},"observation_fields")
    need(observed["scope_hash"]==canonical_hash(scope),"scope_changed")
    need(observed["previous_release_hash"]==canonical_hash(previous),"stale_previous")
    need(observed["candidate_release_hash"]==canonical_hash(candidate),"candidate_mismatch")
    for flag in ("endpoint_closed","dispatch_disabled","pending_changesets_empty",
                 "inflight_empty","sentinel_preserved","artifacts_readback_verified",
                 "no_uncertain_operations"):
        need(observed[flag] is True,flag)
    old=render_release(scope,previous)
    new=render_transition(scope,previous,candidate)
    settled=render_release(scope,candidate)
    arns=policy_arns(scope)
    exact(observed["policies"],POLICY_KEYS,"policy_inventory")
    defaults={k:observe_policy_versions(observed["policies"][k],
                 {"arn":arns[k],"document":old[k],"required_slots":2 if new[k]!=settled[k] else 1}) for k in POLICY_KEYS}
    return {"state":"offline_review_only","aws_action_authorized":False,
            "scope_hash":canonical_hash(scope),"previous_release_hash":canonical_hash(previous),
            "candidate_release_hash":canonical_hash(candidate),"old_default_versions":defaults,
            "candidate_policies":new,"settled_new_only_policies":settled,
            "settle_requires_verified_closed_success":True,
            "candidate_policy_hashes":{k:canonical_hash(v) for k,v in new.items()},
            "approver_ceiling_candidate":approver_candidate(scope,candidate),
            "retain_old_defaults":True,"auto_delete_versions":False,"auto_rollback":False,
            "candidate_phases":phases(scope,candidate),
            "remaining_gates":["immutable_operator_and_deployment_ceilings",
               "resource_policy_and_bucket_constraints","actual_MFA_trust_and_expiry",
               "independent_AWS_policy_validation_and_simulation","actual_exact_readback",
               "separately_reviewed_cleanup_and_rollback","owner_live_creation_approval"]}
