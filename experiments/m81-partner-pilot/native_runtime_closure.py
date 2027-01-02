"""Read-only structural closure and permanent ledger witness for code release.

Not a deployment, freeze, or in-flight proof. Returned facts alone never
authorize a change. The independently maintained private prior ledger witness,
invocation/operation barriers and IAM rotation proof are separate gates.
"""
from __future__ import annotations
import base64

import bootstrap_policy as pilot
import release_authority as r
import release_handoff as handoff
import native_release_changeset as changeset
import native_registrar as registrar
import ledger

MAX_PAGES = 20
SKS = ("request", "result", "outbox")


def require(ok, reason):
    r.need(ok, reason)


def all_rows(call, key, *, marker="NextToken", token_arg="NextToken", **args):
    token = None
    rows, seen = [], set()
    for _ in range(MAX_PAGES):
        page = call(**args, **({token_arg: token} if token is not None else {}))
        require(type(page) is dict and type(page.get(key)) is list, "runtime_page_shape")
        rows.extend(page[key])
        token = page.get(marker)
        if token is None:
            return rows
        require(type(token) is str and 0 < len(token) <= 1024 and token not in seen,
                "runtime_page_token")
        seen.add(token)
    raise ValueError("runtime_pages_incomplete")


def api_read(api, scope):
    a = api.get_api(ApiId=scope["api_id"])
    require(a.get("ApiId") == scope["api_id"] and a.get("Name") == scope["stack"]+"-api"
            and a.get("ProtocolType") == "HTTP" and a.get("DisableExecuteApiEndpoint") is True
            and a.get("Tags",{}).get("Purpose") == "AssistantBridge"
            and a.get("Tags",{}).get("Feed") == scope["stack"], "api_not_closed")
    for method in ("get_routes","get_integrations","get_stages","get_authorizers"):
        require(all_rows(getattr(api,method),"Items",ApiId=scope["api_id"]) == [],
                "api_children_present")
    # Deployments without a stage do not give an endpoint; their lifecycle
    # remains separate. Never issue an HTTP probe or create a temporary route.
    return {"api_id":scope["api_id"],"disabled":True,"children_empty":True}


def function_config(lam, scope, rel, arn, role, names):
    f = lam.get_function_configuration(FunctionName=arn)
    expected_env = {"ROLE":role,"TABLE_NAME":scope["stack"]+"-ledger","FEED_ID":scope["stack"],
                    "PILOT_START_EPOCH":str(scope["start"]),"PILOT_EXPIRES_AT":str(scope["end"]),
                    "PILOT_DISPATCH_ENABLED":"NO","RESOURCE_URL":""}
    env = f.get("Environment",{})
    require(type(env) is dict and not env.get("Error") and type(env.get("Variables")) is dict,
            "lambda_environment_unknown")
    vs=env["Variables"]
    require(all(vs.get(k)==v for k,v in expected_env.items()),"lambda_not_closed")
    # Never include JWT_SUBJECT, other environment values or provider URLs in
    # evidence or errors. Read only the whitelisted closure fields.
    sha=base64.b64encode(bytes.fromhex(rel["zip_sha256"])).decode("ascii")
    revision=f.get("RevisionId")
    require(f.get("FunctionArn")==arn and f.get("FunctionName")==scope["stack"]+"-"+role
            and f.get("Role")==names["roles"][role] and f.get("Version")=="$LATEST"
            and f.get("State")=="Active" and f.get("LastUpdateStatus")=="Successful"
            and f.get("Runtime")=="python3.12" and f.get("Architectures")==["arm64"]
            and f.get("Handler")=="receiver.handler" and f.get("Timeout")==15
            and f.get("CodeSha256")==sha and type(revision) is str and bool(revision),
            "lambda_identity_configuration")
    require(not f.get("DeadLetterConfig",{}).get("TargetArn"),"lambda_dead_letter_present")
    return {"revision":revision,"code_sha256":sha,"timeout_seconds":15}


def lambda_read(lam,mapping_client,scope,rel,names):
    require(mapping_client is not lam,"mapping_inventory_requires_separate_client")
    found={}
    for role,arn in zip(("dot","bot"),names["functions"],strict=True):
        prior=function_config(lam,scope,rel,arn,role,names)
        # AWS does not provide resource-level scope for this List action.
        # Its client is separate from the exact resource observer. The
        # trusted runner must verify the role identities independently.
        require(all_rows(mapping_client.list_event_source_mappings,"EventSourceMappings",
                         marker="NextMarker",token_arg="Marker",FunctionName=arn)==[],
                "lambda_extra_invocation_surface")
        for method,key in (("list_aliases","Aliases"),
                           ("list_function_url_configs","FunctionUrlConfigs"),
                           ("list_function_event_invoke_configs","FunctionEventInvokeConfigs")):
            require(all_rows(getattr(lam,method),key,marker="NextMarker",token_arg="Marker",
                             FunctionName=arn)==[],"lambda_extra_invocation_surface")
        versions=all_rows(lam.list_versions_by_function,"Versions",marker="NextMarker",token_arg="Marker",FunctionName=arn)
        version=registrar.one(versions,"lambda_versions")
        require(version.get("Version")=="$LATEST" and version.get("FunctionArn") in (arn,arn+":$LATEST"),
                "lambda_versions")
        try:
            lam.get_policy(FunctionName=arn)
        except Exception as exc:
            response=getattr(exc,"response",{})
            require(type(response) is dict and response.get("Error",{}).get("Code")=="ResourceNotFoundException"
                    and response.get("ResponseMetadata",{}).get("HTTPStatusCode")==404,
                    "lambda_resource_policy_unknown")
        else:
            raise ValueError("lambda_resource_policy_present")
        count=lam.get_function_concurrency(FunctionName=arn).get("ReservedConcurrentExecutions")
        require(type(count) is int and count in (0,1),"lambda_reserved_concurrency")
        require(function_config(lam,scope,rel,arn,role,names)==prior,"lambda_changed")
        # Zero is a useful observation but does not prove an invocation that
        # had already started or an asynchronous queue is empty.
        found[role]=prior|{"reserved_concurrency":count,"resource_policy_absent":True,
                           "additional_invocation_surfaces_absent":True}
    return found


def table_read(ddb,scope,names):
    t=ddb.describe_table(TableName=scope["stack"]+"-ledger").get("Table")
    require(type(t) is dict and t.get("TableArn")==names["table"]
            and t.get("TableName")==scope["stack"]+"-ledger" and t.get("TableStatus")=="ACTIVE"
            and t.get("DeletionProtectionEnabled") is True and not t.get("Replicas")
            and not t.get("GlobalSecondaryIndexes") and not t.get("LocalSecondaryIndexes")
            and t.get("KeySchema")==[{"AttributeName":"pk","KeyType":"HASH"},{"AttributeName":"sk","KeyType":"RANGE"}]
            and type(t.get("TableId")) is str and bool(t["TableId"]),"ledger_table_identity")
    ttl=ddb.describe_time_to_live(TableName=t["TableName"]).get("TimeToLiveDescription",{})
    require(ttl.get("TimeToLiveStatus")=="DISABLED","ledger_ttl_not_disabled")
    return t["TableId"]


def decoded_item(raw,pk,sk):
    require(type(raw) is dict and set(raw)<={"Item"},"ledger_response_shape")
    if "Item" not in raw:return None
    obj=raw["Item"]
    require(type(obj) is dict and bool(obj),"ledger_item_shape")
    out={}
    for k,v in obj.items():
        require(type(v) is dict and len(v)==1,"ledger_attribute_shape")
        if set(v)=={"S"} and type(v["S"]) is str:out[k]=v["S"]
        elif set(v)=={"N"} and pilot.match(v["N"],r"(0|[1-9][0-9]{0,15})"):out[k]=int(v["N"])
        else:raise ValueError("ledger_attribute_shape")
    require(out.get("pk")==pk and out.get("sk")==sk,"ledger_key_mismatch")
    return out


def ledger_read(ddb,scope,names):
    table_id=table_read(ddb,scope,names)
    pk="partner#"+scope["stack"]
    args=[{"Get":{"TableName":scope["stack"]+"-ledger","Key":{"pk":{"S":pk},"sk":{"S":sk}}}} for sk in SKS]
    response=ddb.transact_get_items(TransactItems=args)
    rows=response.get("Responses")
    require(type(rows) is list and len(rows)==3,"ledger_transaction_incomplete")
    request,result,outbox=[decoded_item(x,pk,sk) for x,sk in zip(rows,SKS,strict=True)]
    if request is None:
        require(result is None and outbox is None,"ledger_orphan_receipt")
        state="unused"
    else:
        require(set(request)=={"pk","sk","kind","request_id","request_digest","expires_at","dispatch_state"}
                and request["kind"]=="ping" and ledger._valid_uuid(request["request_id"])
                and ledger._valid_epoch(request["expires_at"])
                and request["request_digest"]==ledger.request_digest(request["request_id"],request["expires_at"])
                and request["dispatch_state"] in ("unknown","accepted"),"ledger_request_invalid")
        require((result is None)==(outbox is None),"ledger_partial_receipt")
        if result is not None:
            # Same permanent receipt contract as the actual writer, including
            # expired rows. Never use the regular live-read API's expiry to
            # reinterpret a permanent sentinel as absent.
            expected=ledger.Ledger(None,scope["stack"]+"-ledger",scope["stack"])._receipt(
                request,ledger.result_digest(request["request_id"],request["request_digest"]))
            require(result=={"pk":pk,"sk":"result"}|expected
                    and outbox=={"pk":pk,"sk":"outbox"}|expected,"ledger_receipt_mismatch")
        state=("dispatch_unknown" if request["dispatch_state"]=="unknown" else
               "accepted_incomplete" if result is None else "completed")
    require(table_read(ddb,scope,names)==table_id,"ledger_table_changed")
    return {"table_id":table_id,"state":state,"private_row_sha256":r.canonical_hash([request,result,outbox])}


def inspect(cfn,api,lam,ddb,scope,release,stack_id,template,*,mapping_client,first_handoff,now):
    names=pilot.names(r.binding(scope,release))
    require(type(now) is int and scope["start"]<=now<scope["end"],"outside_pilot")
    require(type(first_handoff) is bool and handoff.exact_stack_id(scope,stack_id),"stack_identity")
    role=names["cfrole"] if first_handoff else r.rotation_role_arn(scope)
    # Template bytes must have been registered/verified independently, not
    # supplied by the release candidate as an authority assertion.
    def take():
        stack=changeset.stack_read(cfn,scope,stack_id,template,role)
        require(stack["parameters"].get("PilotApproved")=="YES" and stack["parameters"].get("FeedId")==scope["stack"],
                "closed_application_not_present")
        a=api_read(api,scope);functions=lambda_read(lam,mapping_client,scope,release,names)
        data=ledger_read(ddb,scope,names)
        return stack,a,functions,data
    first=take()
    require(take()==first,"runtime_readback_changed")
    stack,a,functions,data=first
    return {"state":"runtime_closure_observation_only","aws_action_authorized":False,
            "scope_hash":r.canonical_hash(scope),"release_hash":r.canonical_hash(release),
            "stack_id":stack_id,"endpoint_closed":True,"dispatch_disabled":True,
            "function_concurrency_zero":all(f["reserved_concurrency"]==0 for f in functions.values()),
            "ledger_witness":data,"private_provider_evidence_sha256":r.canonical_hash(first),
            "no_inflight":None,"no_unknown_operations":None,"sentinel_preserved":None,
            "remaining_gates":["independent_invocation_permission_freeze_and_drain",
                               "exact_previous_trusted_ledger_witness",
                               "durable_operation_and_external_dispatch_reconciliation",
                               "initial_role_revocation_and_immutable_rotation_role",
                               "independent_approval_and_one_attempt_execution"]}


def compare_ledger_witness(current, trusted_previous):
    """Exact equality with independently obtained previous private evidence.

    Input trust is external to this pure comparison. A caller may not build
    trusted_previous from the candidate's current read or an unverified bool.
    """
    for w in (current,trusted_previous):
        r.exact(w,{"table_id","state","private_row_sha256"},"ledger_witness_shape")
        require(type(w["table_id"]) is str and bool(w["table_id"]) and
                w["state"] in ("unused","dispatch_unknown","accepted_incomplete","completed") and
                pilot.match(w["private_row_sha256"],r"[0-9a-f]{64}"),"ledger_witness_value")
    require(current==trusted_previous,"ledger_witness_changed")
    require(current["state"] in ("unused","completed"),"ledger_unresolved_operation")
    return {"state":"ledger_witness_equal_only","sentinel_preserved":True,"aws_action_authorized":False}
