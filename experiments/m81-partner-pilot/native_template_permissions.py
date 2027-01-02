"""Offline scoped permissions for template preparation and registration.

No role creation, assumption, authorization or AWS calls. Separate trusted
runners must not execute code obtained from the candidate CI artifact.
"""
from __future__ import annotations

import bootstrap_policy as pilot
import native_ci as ci
import native_registrar as reg
import native_registrar_permissions as n
import native_release_template as template
import release_authority as rel

READ_ACTIONS = n.BUCKET + n.LIST + n.READ
WRITE_ACTIONS = READ_ACTIONS + n.WRITE


def restrictions(scope, t0, t1, actions):
    return [n.deny(actions, other_actions=True),
            n.deny("*", condition={"StringNotEqualsIfExists":{"aws:RequestedRegion":reg.REGION}}),
            n.deny("*", condition={"Null":{"aws:CurrentTime":"true"}}),
            n.deny("*", condition={"DateLessThan":{"aws:CurrentTime":t0}}),
            n.deny("*", condition={"DateGreaterThanEquals":{"aws:CurrentTime":t1}}),
            n.deny(actions, condition={"StringNotEqualsIfExists":{"s3:ResourceAccount":scope["account"]}}),
            n.deny(actions, condition={"BoolIfExists":{"aws:SecureTransport":"false"}}),
            n.deny(n.READ, condition={"Null":{"s3:versionid":"true"}})]


def statements(scope, keys, t0, t1, *, write_key=None, patterns=False):
    # A list call takes a bucket ARN and prefix, not the object ARN.
    bucket=n.arn(scope["bucket"])
    objects=[n.arn(scope["bucket"], key) for key in keys]
    actions=WRITE_ACTIONS if write_key is not None else READ_ACTIONS
    grants=[n.allow(n.BUCKET+n.LIST,bucket,None),n.allow(n.READ,objects,None)]
    denied=restrictions(scope,t0,t1,actions)+[
        n.deny(n.BUCKET+n.LIST,bucket,outside=True),
        n.deny(n.READ,objects,outside=True),
        n.deny(n.LIST,bucket,{"StringNotLikeIfExists" if patterns else "StringNotEqualsIfExists":{
            "s3:prefix":list(keys)}}),
        n.deny(n.READ,condition={"StringEquals":{"s3:versionid":"null"}})]
    if not patterns:
        for key,version in keys.items():
            if version is not None:
                denied.append(n.deny(n.READ,n.arn(scope["bucket"],key),
                    {"StringNotEqualsIfExists":{"s3:versionid":version}}))
    if write_key is not None:
        write=n.arn(scope["bucket"],write_key)
        grants.append(n.allow(n.WRITE,write,None))
        denied += [n.deny(n.WRITE,write,outside=True),
                   n.deny(n.WRITE,write,{"StringNotEqualsIfExists":{"s3:if-none-match":"*"}}),
                   n.deny(n.WRITE,write,{"Null":{"s3:x-amz-copy-source":"false"}})]
    return n.doc(grants+denied)


def _fixed(scope, *, writer):
    # Fixed pilot account, bucket, start/end; no Git or per-release input.
    # Glob allows any 64-character string; exact binding enforces hex.
    root="assistant-bridge/"+"?"*64
    name=scope["stack"]+("-template-writer" if writer else "-template-reader")
    runner=f"arn:aws:iam::{scope['account']}:role/assistant-bridge/{name}-runner"
    t0,t1=n.timestamp(scope["start"]),n.timestamp(scope["end"])
    trust={"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"sts:AssumeRole",
        "Principal":{"AWS":runner},"Condition":{"ArnEquals":{"aws:PrincipalArn":runner},
        "StringLike":{"sts:RoleSessionName":"template-*"},
        "DateGreaterThanEquals":{"aws:CurrentTime":t0},"DateLessThan":{"aws:CurrentTime":t1}}}]}
    boundary=statements(scope,[root+".zip",root+".json"],t0,t1,
                        write_key=root+".json" if writer else None,patterns=True)
    return name,runner,trust,boundary


def render(scope, previous, review, registration, source_template_bytes, *, start, end, now,
           plan=None, approved_plan_hash=None):
    """Without a plan: exact versioned reader. With a separately approved
    verified plan: separate exact writer for the one candidate JSON only.

    Recompute the full expected plan from independently pinned Git bytes.
    The caller must actually use template.prepare to verify the old S3 bytes
    and obtain the approved plan; a matching digest is not owner consent.
    """
    previous_binding=rel.binding(scope,previous)
    t0,t1=n.window(start,end,scope["start"],scope["end"],now)
    candidate=template.registered_zip(review,registration,scope)
    rel.need(candidate["zip_sha256"]!=previous["zip_sha256"] and
             candidate["git_commit"]!=previous["git_commit"],"unchanged_release")
    rel.need(reg.digest(candidate["zip_sha256"]),"candidate_digest")
    rel.need(type(source_template_bytes) is bytes and
             0<len(source_template_bytes)<=template.MAX_TEMPLATE and
             ci.sha256(source_template_bytes)==review.source_sha256["template.json"],
             "independent_git_template_digest")
    source=reg.json_unique(source_template_bytes)
    template.code_template_shape(source)
    old=pilot.render_template(source,previous_binding)
    rel.need(ci.sha256(template.content(old))==previous["template_sha256"],
             "previous_template_not_same_structural_source")
    new=pilot.render_template(source,{**scope,**{k:v for k,v in candidate.items() if k!="git_commit"}})
    template.only_code_bindings(old,new)
    raw=template.content(new);sha=ci.sha256(raw)
    rel.need(len(raw)<=template.MAX_TEMPLATE and sha!=previous["template_sha256"],"candidate_template")
    key="assistant-bridge/"+sha+".json"
    expected={"state":"template_candidate_verified_only","aws_action_authorized":False,
              "scope_hash":rel.canonical_hash(scope),"previous_release_hash":rel.canonical_hash(previous),
              "review_hash":review.review_hash,"source_template_sha256":ci.sha256(source_template_bytes),
              "candidate":{**candidate,"template_sha256":sha},"template_key":key,
              "template_bytes":len(raw),"only_code_parameters":list(template.VARIABLES),
              "requires_separate_template_registration_and_deploy_review":True}
    names=pilot.names(previous_binding)
    keys={names["tplkey"]:previous["template_version"],names["zipkey"]:previous["zip_version"],
          registration["release_key"]:candidate["zip_version"]}
    writer=plan is not None
    if writer:
        rel.need(type(plan) is dict and plan==expected and
                 rel.canonical_hash(plan)==rel.canonical_hash(expected)==approved_plan_hash,
                 "template_plan_not_approved")
        # Newly returned VersionId is unknown until the conditional write.
        keys[key]=None
    else:
        rel.need(approved_plan_hash is None,"approval_without_plan")
    name,runner,trust,boundary=_fixed(scope,writer=writer)
    policy=statements(scope,keys,t0,t1,write_key=key if writer else None)
    return {"state":"offline_template_writer_scope" if writer else "offline_template_reader_scope",
            "aws_action_authorized":False,"role_name":name,"trusted_runner_arn":runner,
            "session_name":"template-"+review.execution_id,"session_duration_seconds":n.MAX_WINDOW,
            "starts_at":t0,"expires_at":t1,"trust":trust,"boundary":boundary,"policy":policy,
            "scope_hash":rel.canonical_hash(scope),"previous_release_hash":rel.canonical_hash(previous),
            "review_hash":review.review_hash,"plan_hash":rel.canonical_hash(expected),
            "exact_keys":keys,"write_key":key if writer else None,
            "remaining_gates":["separate_owner_review_and_binding_rotation","trusted_runner_provenance",
              "actual_IAM_and_resource_policy","versioning_owner_and_no_delete_history",
              "single_attempt_ledger_and_retry_disabled","separate_changeset_review"]}
