"""Offline read-only runtime observation permissions.

The structural runtime observer has only exact resource reads. AWS does not
offer resource-level authorization for ListEventSourceMappings, so that
single List action has its own optional, separately reviewed runner/role.
Both are candidates, not permission installation or authorization.
"""
from __future__ import annotations

import bootstrap_policy as pilot
import native_registrar as registrar
import native_registrar_permissions as n
import release_authority as rel
import release_handoff as handoff

CF = ["cloudformation:DescribeStacks"]
API = ["apigateway:GET"]
LAMBDA = ["lambda:GetFunctionConfiguration", "lambda:GetFunctionConcurrency",
          "lambda:GetPolicy", "lambda:ListAliases", "lambda:ListVersionsByFunction",
          "lambda:ListFunctionUrlConfigs", "lambda:ListFunctionEventInvokeConfigs"]
TABLE = ["dynamodb:DescribeTable", "dynamodb:DescribeTimeToLive"]
ITEM = ["dynamodb:GetItem"]
MAPPINGS = ["lambda:ListEventSourceMappings"]


def time_guard(actions, start, end):
    return [n.deny(actions,other_actions=True),
            n.deny("*",condition={"StringNotEqualsIfExists":{"aws:RequestedRegion":pilot.REGION}}),
            n.deny("*",condition={"BoolIfExists":{"aws:SecureTransport":"false"}}),
            n.deny("*",condition={"Null":{"aws:CurrentTime":"true"}}),
            n.deny("*",condition={"DateLessThan":{"aws:CurrentTime":start}}),
            n.deny("*",condition={"DateGreaterThanEquals":{"aws:CurrentTime":end}})]


def exact_resources(names, stack_id):
    return [(CF,stack_id),(API,[names["api"],*[names["api"]+"/"+x for x in
             ("routes","integrations","stages","authorizers")]]),
            (LAMBDA,names["functions"]),(TABLE,names["table"])]


def resource_statements(scope,names,stack_id,start,end):
    actions=CF+API+LAMBDA+TABLE+ITEM
    groups=exact_resources(names,stack_id)
    grants=[n.allow(a,res,None) for a,res in groups]
    deny=time_guard(actions,start,end)+[n.deny(a,res,outside=True) for a,res in groups]
    # TransactGetItems authorizes underlying GetItem operations. Require the
    # exact transaction and partition key; IAM has no sort-key constraint.
    constraints={"dynamodb:EnclosingOperation":"TransactGetItems",
                 "dynamodb:LeadingKeys":"partner#"+scope["stack"]}
    grants.append(n.allow(ITEM,names["table"],{"ForAllValues:StringEquals":constraints,
                                             "Null":{k:"false" for k in constraints}}))
    deny.append(n.deny(ITEM,names["table"],outside=True))
    for key,value in constraints.items():
        deny.extend([n.deny(ITEM,condition={"Null":{key:"true"}}),
                     n.deny(ITEM,condition={"ForAnyValue:StringNotEquals":{key:value}})])
    return n.doc(grants+deny)


def mapping_statements(start,end):
    # No resource or request-FunctionName condition exists for this action.
    # A different fixed runner must call exact FunctionName filters; this
    # policy alone permits regional mapping metadata enumeration.
    return n.doc([n.allow(MAPPINGS,"*",None)]+time_guard(MAPPINGS,start,end))


def fixed(scope,suffix,session_prefix):
    name=scope["stack"]+"-"+suffix
    runner=f"arn:aws:iam::{scope['account']}:role/assistant-bridge/{name}-runner"
    start,end=n.timestamp(scope["start"]),n.timestamp(scope["end"])
    trust={"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"sts:AssumeRole",
        "Principal":{"AWS":runner},"Condition":{"ArnEquals":{"aws:PrincipalArn":runner},
        "StringLike":{"sts:RoleSessionName":session_prefix+"-*"},
        "DateGreaterThanEquals":{"aws:CurrentTime":start},"DateLessThan":{"aws:CurrentTime":end}}}]}
    return name,runner,trust,start,end


def render(scope,release,stack_id,execution_id,*,start,end,now,mapping_inventory=False):
    names=pilot.names(rel.binding(scope,release))
    rel.need(handoff.exact_stack_id(scope,stack_id),"stack_id")
    rel.need(registrar.uuid_id(execution_id),"execution_id")
    rel.need(type(mapping_inventory) is bool,"mapping_inventory_flag")
    t0,t1=n.window(start,end,scope["start"],scope["end"],now)
    suffix="runtime-mapping-inventory" if mapping_inventory else "runtime-observer"
    prefix="mapping" if mapping_inventory else "runtime"
    name,runner,trust,p0,p1=fixed(scope,suffix,prefix)
    if mapping_inventory:
        boundary,policy=mapping_statements(p0,p1),mapping_statements(t0,t1)
    else:
        boundary=resource_statements(scope,names,names["stack"],p0,p1)
        policy=resource_statements(scope,names,stack_id,t0,t1)
    return {"state":"offline_mapping_inventory_review_only" if mapping_inventory else "offline_exact_runtime_observer",
            "aws_action_authorized":False,"role_name":name,"trusted_runner_arn":runner,
            "session_name":prefix+"-"+execution_id,"session_duration_seconds":n.MAX_WINDOW,
            "starts_at":t0,"expires_at":t1,"trust":trust,"boundary":boundary,"policy":policy,
            "scope_hash":rel.canonical_hash(scope),"release_hash":rel.canonical_hash(release),
            "stack_id":stack_id,"exact_function_arns":names["functions"],
            "mapping_inventory_accountwide_read":mapping_inventory,
            "mapping_inventory_requires_separate_owner_review":True,
            "remaining_gates":["trusted_runner_fixed_provenance","actual_provider_IAM_and_resource_policy",
                               "exact_mapping_FunctionName_filter","readback_identity_and_exclusive_freeze",
                               "inflight_and_unknown_operation_reconciliation"]}
