"""Offline feasibility assessment for version-release immutable ceilings.

No live AWS calls. No generated document may be installed yet. The narrow
candidate intentionally covers code-only updates of the exact fixed template,
not initial deployment, phase changes, cleanup, or infrastructure mutations.
"""
from __future__ import annotations

import copy
import hashlib
import json
from collections import defaultdict
import bootstrap_policy as p
import release_authority as r

def values(v):
    return v if type(v) is list else [v]

def policy_size(v):
    return len(json.dumps(v,separators=(",",":"),ensure_ascii=True))

def code_only_template_gate(scope, previous, candidate, old_bytes, new_bytes, source):
    """Strict shape check against a separately verified Git source template.

    Actual S3 byte/VersionId and running stack readbacks remain required.
    Does not authorize an apply.
    """
    def unique(pairs):
        obj={}
        for k,v in pairs:
            r.need(k not in obj,"duplicate_json_key")
            obj[k]=v
        return obj
    for release,raw in ((previous,old_bytes),(candidate,new_bytes)):
        b=r.binding(scope,release)
        r.need(type(raw) is bytes and hashlib.sha256(raw).hexdigest()==release["template_sha256"],
               "template_byte_digest")
        actual=json.loads(raw.decode("utf-8"),object_pairs_hook=unique)
        expected=p.render_template(source,b)
        r.need(actual==expected,"outside_code_only_template")
    r.need(previous["git_commit"]!=candidate["git_commit"],"same_release")
    r.need(previous["zip_sha256"]!=candidate["zip_sha256"],"no_code_change")
    return {"state":"offline_code_only_shape_match","aws_action_authorized":False,
            "source_shape_hash":r.canonical_hash(source),
            "old_template_hash":previous["template_sha256"],
            "new_template_hash":candidate["template_sha256"]}

def grouped_resource_denies(allowed):
    by_action=defaultdict(set)
    for st in allowed:
        r.need(st["Effect"]=="Allow" and "Action" in st and "Resource" in st,"unexpected_statement")
        for action in values(st["Action"]):
            r.need("*" not in action and "?" not in action,"wildcard_action")
            by_action[action].update(values(st["Resource"]))
    by_resources=defaultdict(list)
    for action,resources in sorted(by_action.items()):
        by_resources[tuple(sorted(resources))].append(action)
    denies=[]
    for i,(res,actions) in enumerate(sorted(by_resources.items())):
        if "*" not in res:
            denies.append(r.deny("ResourceScope"+str(i),actions,not_resource=list(res)))
    return sorted(by_action),denies

def guards(scope,allowed,mfa):
    actions,by_resource=grouped_resource_denies(allowed)
    result=[r.deny("ActionsOutsideScope",not_action=actions,resource="*"),*by_resource,
         r.deny("TimeMissing","*","*",cond={"Null":{"aws:CurrentTime":"true"}}),
         r.deny("BeforeStart","*","*",cond={"DateLessThan":{"aws:CurrentTime":p.iso(scope["start"])}}),
         r.deny("AfterEnd","*","*",cond={"DateGreaterThanEquals":{"aws:CurrentTime":r.deadline(scope)}})]
    if mfa:
        result.append(r.deny("MfaRequired","*","*",cond={"BoolIfExists":{"aws:MultiFactorAuthPresent":"false"}}))
    regional=sorted({a.split(":")[0]+":*" for a in actions if not a.startswith("iam:")})
    if regional:
        result.append(r.deny("TokyoOnly",regional,"*",
              cond={"StringNotEqualsIfExists":{"aws:RequestedRegion":p.REGION}}))
    return result

def full_scope_assessment(scope,release,bound_source):
    # Measure the existing all-phase CFN identity grants before any attempted
    # rotation, not an installable boundary. In particular Lambda AddPermission
    # can bind a different API source while retaining the same service principal.
    b=r.binding(scope,release)
    old=p.make_policies(b,bound_source)
    allowed=[s for k in ("deployment-core","deployment-iam-api","deployment-artifacts")
                for s in old[k]["Statement"]]
    union=p.policy(allowed)
    action_names,denies=grouped_resource_denies(allowed)
    scope_only=p.policy([{"Effect":"Allow","Action":"*","Resource":"*"},*guards(scope,allowed,False)])
    return {"state":"not_installable_scope_measurement","identity_union_chars":policy_size(union),
            "action_resource_guard_chars":policy_size(scope_only),
            "iam_limit":r.LIMIT,"legacy_action_count":len(action_names),
            "identity_union_fits":policy_size(union)<=r.LIMIT,
            "resource_action_only_fits":policy_size(scope_only)<=r.LIMIT,
            "blockers":["resource_policy_source_arn_not_an_AddPermission_condition",
                "immutable_role_trust_and_runtime_policy_write_boundaries",
                "initial_install_cleanup_and_rotation_have_different_action_sets",
                "scope_only_measurement_not_complete_policy"],
            "aws_action_authorized":False}

def compact_candidate(allowed,denies):
    rows=copy.deepcopy([*allowed,*denies])
    for row in rows:
        row.pop("Sid",None)
        for key in ("Action","NotAction","Resource","NotResource"):
            if type(row.get(key)) is list and len(row[key])==1:
                row[key]=row[key][0]
    doc=p.policy(rows)
    r.need(policy_size(doc)<=r.LIMIT,"immutable_ceiling_limit")
    return doc

def narrow_rotation_ceilings(scope,release):
    n=p.names(r.binding(scope,release))
    rotation_role=r.rotation_role_arn(scope)
    phases=scope["stack"]+"-*-code"
    template_pattern=f"https://s3.{p.REGION}.amazonaws.com/{scope['bucket']}/assistant-bridge/*.json?versionId=*"
    # Pattern only limits the dedicated namespace; mutable identity policy
    # retains exact version URL, phase and S3 VersionId. Never trust a wildcard
    # as an approved template or exact change-set identifier.
    artifacts=[n["bucket"]+"/assistant-bridge/*.zip",n["bucket"]+"/assistant-bridge/*.json"]
    cf_actions=["lambda:GetFunction","lambda:GetFunctionConfiguration","lambda:GetFunctionConcurrency",
                "lambda:GetPolicy","lambda:ListTags","lambda:UpdateFunctionCode"]
    def op(extra=None,region=False):
        return r.condition(scope,mfa=True,extra=extra,region=region)
    def cf(extra=None):
        return r.condition(scope,region=True,extra=extra)
    cf_allow=[
        p.stmt("ReadAndUpdateOnlyFixedFunctions",cf_actions,n["functions"],cf()),
        p.stmt("ReadArtifactVersionOnly","s3:GetObjectVersion",artifacts,
            cf({"StringEquals":{"s3:ResourceAccount":scope["account"]}}))
    ]
    cf_deny=guards(scope,cf_allow,False)+[
        r.deny("ArtifactAccountOnly","s3:GetObjectVersion","*",
              cond={"StringNotEqualsIfExists":{"s3:ResourceAccount":scope["account"]}})
    ]
    op_allow=[
        p.stmt("CreateDedicatedChangeSet","cloudformation:CreateChangeSet",n["stack"],
            op({"StringEquals":{"cloudformation:RoleArn":rotation_role},
                "StringLike":{"cloudformation:TemplateUrl":template_pattern,
                              "cloudformation:ChangeSetName":phases}},True)),
        p.stmt("ExecuteOrDeleteReviewedPhase",["cloudformation:ExecuteChangeSet","cloudformation:DeleteChangeSet"],n["stack"],
            op({"StringLike":{"cloudformation:ChangeSetName":phases}},True)),
        p.stmt("ReadDedicatedStack",["cloudformation:DescribeStacks","cloudformation:DescribeStackEvents",
                        "cloudformation:ListStackResources","cloudformation:DescribeChangeSet","cloudformation:ListChangeSets"],n["stack"],op(region=True)),
        p.stmt("ReadDedicatedDeploymentRole","iam:GetRole",rotation_role,op()),
        p.stmt("PassDedicatedDeploymentRole","iam:PassRole",rotation_role,
            op({"StringEquals":{"iam:PassedToService":"cloudformation.amazonaws.com"}})),
        p.stmt("ReadDedicatedTemplateVersion","s3:GetObjectVersion",artifacts[1],
            op({"StringEquals":{"s3:ResourceAccount":scope["account"]}},True))
    ]
    op_deny=guards(scope,op_allow,True)+[
        r.deny("ExactCfnRole","cloudformation:CreateChangeSet","*",
            cond={"StringNotEqualsIfExists":{"cloudformation:RoleArn":rotation_role}}),
        r.deny("DedicatedTemplateNamespace","cloudformation:CreateChangeSet","*",
            cond={"StringNotLikeIfExists":{"cloudformation:TemplateUrl":template_pattern}}),
        r.deny("DedicatedPhaseNamespace",["cloudformation:CreateChangeSet","cloudformation:ExecuteChangeSet","cloudformation:DeleteChangeSet"],"*",
            cond={"StringNotLikeIfExists":{"cloudformation:ChangeSetName":phases}}),
        r.deny("OnlyCfnAssumesPassedRole","iam:PassRole","*",
            cond={"StringNotEqualsIfExists":{"iam:PassedToService":"cloudformation.amazonaws.com"}}),
        r.deny("ArtifactAccountOnly","s3:GetObjectVersion","*",
            cond={"StringNotEqualsIfExists":{"s3:ResourceAccount":scope["account"]}})
    ]
    return {"state":"offline_code_only_ceiling_candidate","aws_action_authorized":False,
            "operator":compact_candidate(op_allow,op_deny),
            "deployment":compact_candidate(cf_allow,cf_deny),
            "needs":["initial_fixed_stack_and_applied_role_transfer_readbacks","actual_AWS_authorization_simulation",
              "exact_mutable_identity_binding_and_approved_change_set_ID","actual_CFN_required_read_actions",
              "immutable_root_controlled_resource_policies","separate_close_and_cleanup_roles",
              "explicit_owner_approval"]}
