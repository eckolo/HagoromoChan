"""Offline first code-release role handoff checks.

The existing fixed pilot remains unchanged. This is not a deployer; no AWS
calls, role creation, role changes, approval, or execution. Each independent
stage has separately verified private evidence. Unknown means do not advance.
"""
from __future__ import annotations
import re
import bootstrap_policy as p
import release_authority as r

STAGES=("preflight","closed_resources","artifact_binding","delegation",
        "closed_application","identity_and_ordered_pilot_phases",
        "closed_release_handoff","code_release","structural_iac_review","close_cleanup")
UUID=r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"

def exact_stack_id(scope,value):
    prefix=p.names({**scope,"zip_sha256":"1"*64})["stack"][:-1]
    return p.match(value,re.escape(prefix)+UUID) and not value.endswith("00000000-0000-0000-0000-000000000000")

def expected_changeset_id(scope,name,value):
    prefix=f"arn:aws:cloudformation:{p.REGION}:{scope['account']}:changeSet/{name}/"
    return p.match(value,re.escape(prefix)+UUID) and not value.endswith("00000000-0000-0000-0000-000000000000")

def exact_code_changes(changes):
    # These are normalized provider facts. A separate adapter must reject
    # unknown/opaque/missing details from DescribeChangeSet; no fake booleans.
    r.need(type(changes) is list and len(changes)==2,"changeset_cardinality")
    seen=set()
    for change in changes:
        r.exact(change,{"logical_id","resource_type","action","replacement","property_names","details_complete"},
                "change_shape")
        name=change["logical_id"]
        r.need(name in ("DotFunction","BotFunction") and name not in seen,"new_or_duplicate_resource")
        r.need(change["resource_type"]=="AWS::Lambda::Function" and change["action"]=="Modify" and
               change["replacement"]=="False" and change["property_names"]==["Code"] and
               change["details_complete"] is True,"outside_code_only_diff")
        seen.add(name)
    return seen=={"DotFunction","BotFunction"}

def closed_facts(obs):
    for k in ("endpoint_closed","dispatch_disabled","no_inflight","sentinel_preserved",
              "no_unknown_operations","no_unreviewed_changesets"):
        r.need(obs[k] is True,k)

def plan_first_handoff(scope, previous, candidate, obs, *, now):
    r.binding(scope,previous);r.binding(scope,candidate)
    r.need(type(now) is int and scope["start"]<=now<scope["end"],"outside_pilot")
    r.exact(obs,{"scope_hash","previous_hash","candidate_hash","stack_id","stack_status","current_stack_role",
                 "initial_operator_grants_revoked","initial_role_write_authority_frozen",
                 "rotation_role_trust_boundary_verified","rollback_read_binding_verified",
                 "endpoint_closed","dispatch_disabled","no_inflight","sentinel_preserved",
                 "no_unknown_operations","no_unreviewed_changesets","template_shape_verified",
                 "closed_parameters_verified","reviewed_change_set_id","reviewed_change_set_name",
                 "create_request_role_arn","create_request_template_url","change_set_status",
                 "change_set_execution_status","change_set_changes"},"handoff_observation_fields")
    r.need(obs["scope_hash"]==r.canonical_hash(scope),"scope_changed")
    r.need(obs["previous_hash"]==r.canonical_hash(previous) and obs["candidate_hash"]==r.canonical_hash(candidate),
           "release_changed")
    r.need(exact_stack_id(scope,obs["stack_id"]),"stack_id")
    old_names=p.names(r.binding(scope,previous))
    new_names=p.names(r.binding(scope,candidate))
    role=r.rotation_role_arn(scope)
    r.need(role!=old_names["cfrole"] and obs["current_stack_role"]==old_names["cfrole"],"unexpected_stack_role")
    r.need(obs["stack_status"] in ("CREATE_COMPLETE","UPDATE_COMPLETE"),"stack_not_stable")
    closed_facts(obs)
    for k in ("initial_operator_grants_revoked","initial_role_write_authority_frozen",
              "rotation_role_trust_boundary_verified","rollback_read_binding_verified",
              "template_shape_verified","closed_parameters_verified"):
        r.need(obs[k] is True,k)
    phase=r.phases(scope,candidate)[0]
    r.need(obs["reviewed_change_set_name"]==phase and expected_changeset_id(scope,phase,obs["reviewed_change_set_id"]),"changeset_id")
    # The controlled create request is private, exact evidence. Do not
    # fabricate a RoleARN field in DescribeChangeSet; actual stack RoleARN is
    # required after execution as an independent provider readback.
    r.need(obs["create_request_role_arn"]==role and obs["create_request_template_url"]==new_names["tplurl"],"create_binding")
    r.need(obs["change_set_status"]=="CREATE_COMPLETE" and obs["change_set_execution_status"]=="AVAILABLE","changeset_not_available")
    r.need(exact_code_changes(obs["change_set_changes"]),"code_only_diff")
    return {"state":"offline_handoff_review_only","aws_action_authorized":False,
            "phase_order":list(STAGES),"scope_hash":obs["scope_hash"],
            "candidate_hash":obs["candidate_hash"],"previous_hash":obs["previous_hash"],
            "expected_stack_id":obs["stack_id"],"expected_change_set_id":obs["reviewed_change_set_id"],
            "expected_rotation_role":role,
            "stop_on_unknown":True,"automatic_rollback_instruction":False,
            "preserve_previous_read_binding":True,"requires_separate_owner_review":True}

def post_handoff(scope, candidate, plan, obs, *, now):
    r.binding(scope,candidate)
    r.exact(obs,{"stack_id","stack_status","stack_role","scope_hash","candidate_hash",
                 "change_set_id","initial_grants_still_revoked","initial_role_still_frozen",
                 "endpoint_closed","dispatch_disabled","no_inflight","sentinel_preserved",
                 "no_unknown_operations","no_unreviewed_changesets","exact_applied_artifacts_verified",
                 "rotation_role_and_immutable_boundary_verified"},"post_handoff_fields")
    r.need(type(now) is int and scope["start"]<=now<scope["end"],"outside_pilot")
    r.need(plan.get("state")=="offline_handoff_review_only" and plan.get("aws_action_authorized") is False,
           "plan_state")
    r.need(plan.get("scope_hash")==obs["scope_hash"]==r.canonical_hash(scope) and
           plan.get("candidate_hash")==obs["candidate_hash"]==r.canonical_hash(candidate),"scope_or_release_changed")
    r.need(exact_stack_id(scope,obs["stack_id"]) and obs["stack_id"]==plan.get("expected_stack_id"),
           "stack_id")
    r.need(obs["change_set_id"]==plan.get("expected_change_set_id") and
           expected_changeset_id(scope,r.phases(scope,candidate)[0],obs["change_set_id"]),"changeset_id")
    r.need(obs["stack_status"]=="UPDATE_COMPLETE" and obs["stack_role"]==plan.get("expected_rotation_role")==r.rotation_role_arn(scope),
           "role_transition_unconfirmed")
    closed_facts(obs)
    for key in ("initial_grants_still_revoked","initial_role_still_frozen","exact_applied_artifacts_verified",
                "rotation_role_and_immutable_boundary_verified"):
        r.need(obs[key] is True,key)
    return {"state":"offline_settlement_review_only","aws_action_authorized":False,
            "settled_new_only_policies":r.render_release(scope,candidate),
            "automatic_delete":False,"automatic_reopen":False,
            "actual_settlement_requires_private_readback":True}
