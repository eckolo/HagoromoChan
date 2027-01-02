"""Read-only CloudFormation provider-evidence adapter for a code-only release.

No CreateChangeSet or ExecuteChangeSet invocation, IAM mutation, deployment,
or automatic approval. The exact create journal is an independently obtained
record of the controlled request and successful provider response, not an
assertion supplied by the build or synthesized from DescribeChangeSet.
"""
from __future__ import annotations
import copy
import datetime as dt
import json
import re

import native_release_template as t
import native_registrar as registrar
import bootstrap_policy as pilot
import release_authority as r
import release_handoff as handoff

MAX_PAGES = 20
MASK = "****"
VARIABLES = {"ArtifactKey":"S3Key","ArtifactVersion":"S3ObjectVersion"}


def require(ok, reason):
    r.need(ok,reason)


def iso_time(value):
    if isinstance(value,dt.datetime):
        require(value.tzinfo is not None,"provider_time")
        return value.astimezone(dt.timezone.utc).isoformat()
    require(type(value) is str,"provider_time")
    try:
        date=dt.datetime.fromisoformat(value.replace("Z","+00:00"))
    except ValueError:
        raise ValueError("provider_time") from None
    require(date.tzinfo is not None,"provider_time")
    return date.astimezone(dt.timezone.utc).isoformat()


def read_templates(s3,scope,previous,candidate):
    registrar.versioning(s3,scope["bucket"],scope["account"])
    old,new=pilot.names(r.binding(scope,previous)),pilot.names(r.binding(scope,candidate))
    a=t.read_exact(s3,scope,old["tplkey"],previous["template_version"],previous["template_sha256"],t.MAX_TEMPLATE)
    b=t.read_exact(s3,scope,new["tplkey"],candidate["template_version"],candidate["template_sha256"],t.MAX_TEMPLATE)
    before,after=registrar.json_unique(a),registrar.json_unique(b)
    t.only_code_bindings(before,after)
    for obj,rel in ((before,previous),(after,candidate)):
        expected=code_values(scope,rel)
        require(obj["Parameters"]["ArtifactBucket"]["AllowedValues"]==[expected["S3Bucket"]]
                and obj["Parameters"]["ArtifactKey"]["AllowedValues"]==[expected["S3Key"]]
                and obj["Parameters"]["ArtifactVersion"]["AllowedValues"]==[expected["S3ObjectVersion"]],
                "registered_template_binding_mismatch")
    require(a==t.content(before) and b==t.content(after),"registered_template_serialization")
    for n,rel in ((old,previous),(new,candidate)):
        t.read_exact(s3,scope,n["zipkey"],rel["zip_version"],rel["zip_sha256"],registrar.MAX_OUTER)
    return before,after


def parameter_map(rows, template):
    require(type(rows) is list and type(template.get("Parameters")) is dict,"parameter_shape")
    expected=template["Parameters"]
    out={}
    for row in rows:
        require(type(row) is dict and set(row)<={"ParameterKey","ParameterValue","UsePreviousValue"},
                "opaque_parameter_fields")
        key=row.get("ParameterKey")
        require(type(key) is str and key in expected and key not in out and
                type(row.get("ParameterValue")) is str,"parameter_identity")
        value=row["ParameterValue"]; spec=expected[key]
        if spec.get("NoEcho") is True:
            # Do not accept or reveal an unmasked subject. Request-side
            # UsePreviousValue and complete resource evidence are separate.
            require(value==MASK,"unmasked_or_unknown_subject")
        elif "AllowedValues" in spec:
            require(value in [str(v) for v in spec["AllowedValues"]],"parameter_not_bound")
        if "UsePreviousValue" in row:
            require(type(row["UsePreviousValue"]) is bool,"parameter_use_previous")
        out[key]=value
    require(set(out)==set(expected),"missing_parameters")
    return out


def tag_map(rows):
    require(type(rows) is list,"tags_unknown")
    out={}
    for row in rows:
        require(type(row) is dict and set(row)=={"Key","Value"} and
                type(row["Key"]) is str and type(row["Value"]) is str and row["Key"] not in out,
                "tag_shape")
        out[row["Key"]]=row["Value"]
    return out


def expected_create(scope,previous,candidate,stack_id,bound_template,prior_tags,client_token):
    """Pure exact request plan (no API call). All unchanged params use previous."""
    r.binding(scope,previous);r.binding(scope,candidate)
    require(handoff.exact_stack_id(scope,stack_id),"stack_id")
    require(registrar.uuid_id(client_token),"create_token")
    names=pilot.names(r.binding(scope,candidate));phase=r.phases(scope,candidate)[0]
    parameters=[]
    for name in sorted(bound_template["Parameters"]):
        if name=="ArtifactKey":
            parameters.append({"ParameterKey":name,"ParameterValue":names["zipkey"]})
        elif name=="ArtifactVersion":
            parameters.append({"ParameterKey":name,"ParameterValue":candidate["zip_version"]})
        else:
            parameters.append({"ParameterKey":name,"UsePreviousValue":True})
    return {"StackName":stack_id,"ChangeSetName":phase,"ChangeSetType":"UPDATE",
            "TemplateURL":names["tplurl"],"RoleARN":r.rotation_role_arn(scope),
            "Parameters":parameters,"Capabilities":["CAPABILITY_NAMED_IAM"],
            "IncludeNestedStacks":False,"ImportExistingResources":False,
            "NotificationARNs":[],"Tags":[{"Key":k,"Value":v} for k,v in sorted(prior_tags.items())],
            "ClientToken":client_token}


def stack_read(cfn,scope,stack_id,template,expected_role):
    response=cfn.describe_stacks(StackName=stack_id)
    require(not response.get("NextToken"),"stack_read_pagination")
    s=registrar.one(response.get("Stacks"),"stack_cardinality")
    require(s.get("StackId")==stack_id and s.get("StackName")==scope["stack"]
             and s.get("StackStatus") in ("CREATE_COMPLETE","UPDATE_COMPLETE")
             and s.get("RoleARN")==expected_role,"stack_identity_role_status")
    require(s.get("NotificationARNs",[])==[] and not s.get("ParentId") and not s.get("RootId"),
            "stack_notification_or_nesting")
    params=parameter_map(s.get("Parameters"),template)
    require(all(params.get(k)=="NO" for k in ("MetadataEnabled","IngressEnabled","DispatchEnabled")),
            "stack_parameters_not_closed")
    return {"stack_id":stack_id,"stack_status":s["StackStatus"],"role":expected_role,
            "parameters":params,"tags":tag_map(s.get("Tags",[])),
            "created_at":iso_time(s["CreationTime"]),
            "updated_at":iso_time(s["LastUpdatedTime"]) if s.get("LastUpdatedTime") else None}


def template_read(cfn,stack_id,changeset_id,expected):
    for stage in ("Original","Processed"):
        args={"StackName":stack_id,"TemplateStage":stage}
        if changeset_id:
            args["ChangeSetName"]=changeset_id
        out=cfn.get_template(**args)
        body=out.get("TemplateBody")
        # Unknown YAML/SDK representation or transforms are not silently
        # resolved. Actual provider response format must be verified first.
        require(type(body) is str and 0<len(body.encode("utf-8"))<=t.MAX_TEMPLATE,"template_body_unknown")
        obj=registrar.json_unique(body.encode("utf-8"))
        require(obj==expected,"provider_template_mismatch")


def pages(call,key,**kwargs):
    tokens=set();token=None
    for _ in range(MAX_PAGES):
        p=call(**kwargs,**({"NextToken":token} if token else {}))
        require(type(p) is dict and type(p.get(key)) is list,"provider_page_shape")
        yield p
        token=p.get("NextToken")
        if token is None:
            return
        require(type(token) is str and 0<len(token)<=1024 and token not in tokens,"provider_page_cycle")
        tokens.add(token)
    raise ValueError("provider_pages_incomplete")


def unique_changeset(cfn,stack_id,changeset_id,phase):
    rows=[]
    for p in pages(cfn.list_change_sets,"Summaries",StackName=stack_id):
        rows.extend(p["Summaries"])
    x=registrar.one(rows,"additional_or_missing_changeset")
    require(x.get("StackId")==stack_id and x.get("ChangeSetId")==changeset_id and x.get("ChangeSetName")==phase
            and x.get("Status")=="CREATE_COMPLETE" and x.get("ExecutionStatus")=="AVAILABLE"
            and not x.get("ParentChangeSetId"),"listed_changeset_identity")


def code_values(scope,rel):
    return {"S3Bucket":scope["bucket"],"S3Key":pilot.names(r.binding(scope,rel))["zipkey"],
            "S3ObjectVersion":rel["zip_version"]}


def object_value(value,expected):
    require(type(value) is str,"opaque_property_value")
    if type(expected) is str and value==expected:
        return
    # Some JSON property values may be JSON encoded; exact scalar/object
    # comparison, not textual substring/extraction.
    try:
        parsed=registrar.json_unique(value.encode("utf-8"))
    except (ValueError,TypeError,UnicodeError):
        raise ValueError("opaque_property_value") from None
    require(parsed==expected,"property_value_mismatch")


def context_without_code(raw,expected):
    require(type(raw) is str and 0<len(raw.encode("utf-8"))<=t.MAX_TEMPLATE,"missing_resource_context")
    obj=registrar.json_unique(raw.encode("utf-8"))
    require(type(obj) is dict and type(obj.get("Properties")) is dict,"resource_context_shape")
    p=obj["Properties"]
    require(p.pop("Code",None)==expected,"resource_context_code")
    return obj


def normalize_resource(row,scope,previous,candidate):
    require(type(row) is dict and row.get("Type")=="Resource" and type(row.get("ResourceChange")) is dict,
            "resource_change_type")
    x=row["ResourceChange"];logical=x.get("LogicalResourceId")
    suffix={"DotFunction":"dot","BotFunction":"bot"}
    require(logical in suffix and x.get("ResourceType")=="AWS::Lambda::Function" and
            x.get("Action")=="Modify" and x.get("Replacement")=="False" and x.get("Scope")==["Properties"]
            and x.get("PhysicalResourceId")==scope["stack"]+"-"+suffix[logical] and
            not x.get("PolicyAction") and not x.get("ChangeSetId") and not x.get("ModuleInfo"),
            "resource_not_exact_code_only")
    old,new=code_values(scope,previous),code_values(scope,candidate)
    require(context_without_code(x.get("BeforeContext"),old)==context_without_code(x.get("AfterContext"),new),
            "noncode_resource_context_changed")
    details=x.get("Details")
    require(type(details) is list and 1<=len(details)<=2,"change_detail_count")
    seen=set()
    for d in details:
        require(type(d) is dict and d.get("Evaluation")=="Static" and
                d.get("ChangeSource") in ("ParameterReference","DirectModification"),"unknown_change_detail")
        target=d.get("Target",{})
        require(type(target) is dict and target.get("Attribute")=="Properties" and
                target.get("RequiresRecreation")=="Never" and target.get("AttributeChangeType")=="Modify"
                and not target.get("Drift") and not target.get("BeforeValueFrom") and not target.get("AfterValueFrom"),
                "change_target_unknown")
        path=target.get("Path")
        require(type(path) is str and path in ("/Properties/Code","/Properties/Code/S3Key","/Properties/Code/S3ObjectVersion")
                and path not in seen,"outside_code_property_path")
        seen.add(path)
        part=path.rsplit("/",1)[-1]
        require(target.get("Name") in ("Code",part),"outside_code_property_name")
        if d["ChangeSource"]=="ParameterReference":
            require(d.get("CausingEntity") in (VARIABLES.keys() if part=="Code" else
                 [k for k,v in VARIABLES.items() if v==part]),"change_cause_mismatch")
        else:
            require(d.get("CausingEntity") in (None,""),"unknown_direct_change_cause")
        object_value(target.get("BeforeValue"),old if part=="Code" else old[part])
        object_value(target.get("AfterValue"),new if part=="Code" else new[part])
    require(seen=={"/Properties/Code"} or seen=={"/Properties/Code/S3Key","/Properties/Code/S3ObjectVersion"},
            "incomplete_code_properties")
    return {"logical_id":logical,"resource_type":"AWS::Lambda::Function","action":"Modify",
            "replacement":"False","property_names":["Code"],"details_complete":True}


def describe(cfn,scope,previous,candidate,stack,changeset_id,phase,template):
    rows=[];head=None
    for page in pages(cfn.describe_change_set,"Changes",ChangeSetName=changeset_id,StackName=stack["stack_id"],
                      IncludePropertyValues=True):
        require(page.get("StackId")==stack["stack_id"] and page.get("StackName")==scope["stack"]
                and page.get("ChangeSetId")==changeset_id and page.get("ChangeSetName")==phase
                and page.get("Status")=="CREATE_COMPLETE" and page.get("ExecutionStatus")=="AVAILABLE",
                "described_changeset_identity")
        require(not any(page.get(k) for k in ("ParentChangeSetId","RootChangeSetId","IncludeNestedStacks",
                    "ImportExistingResources","DeploymentMode","DeploymentConfig","OnStackFailure",
                    "RollbackConfiguration","StackDriftStatus")),"unsupported_changeset_mode")
        require(page.get("Capabilities")==["CAPABILITY_NAMED_IAM"] and page.get("NotificationARNs",[])==[],
                "changeset_capability_or_notification")
        params=parameter_map(page.get("Parameters"),template)
        expected=dict(stack["parameters"])
        expected.update(ArtifactKey=code_values(scope,candidate)["S3Key"],ArtifactVersion=candidate["zip_version"])
        require(params==expected and tag_map(page.get("Tags",[]))==stack["tags"],"changed_noncode_parameter_or_tag")
        summary={"created_at":iso_time(page["CreationTime"]),"parameters":params,"tags":stack["tags"]}
        if head is None:head=summary
        require(summary==head,"changeset_pages_changed")
        rows.extend(page["Changes"])
    normalized=[normalize_resource(x,scope,previous,candidate) for x in rows]
    require(handoff.exact_code_changes(normalized),"not_exact_two_code_changes")
    # Bind complete provider detail/context in a private digest, not merely
    # the normalized classification; never return raw resource context.
    raw_digest=r.canonical_hash(sorted(rows,key=lambda x:x["ResourceChange"]["LogicalResourceId"]))
    return sorted(normalized,key=lambda x:x["logical_id"]),head,raw_digest


def inspect(cfn,s3,scope,previous,candidate,stack_id,create_journal,*,first_handoff,now):
    r.binding(scope,previous);r.binding(scope,candidate)
    require(type(now) is int and scope["start"]<=now<scope["end"],"outside_pilot")
    require(type(first_handoff) is bool and handoff.exact_stack_id(scope,stack_id),"stack_id")
    before,after=read_templates(s3,scope,previous,candidate)
    role=pilot.names(r.binding(scope,previous))["cfrole"] if first_handoff else r.rotation_role_arn(scope)
    stack=stack_read(cfn,scope,stack_id,before,role)
    r.exact(create_journal,{"request","response"},"create_journal_shape")
    req,resp=create_journal["request"],create_journal["response"]
    require(type(req) is dict and r.canonical_hash(req)==r.canonical_hash(expected_create(scope,previous,candidate,stack_id,after,
                stack["tags"],req.get("ClientToken"))),"controlled_create_request_mismatch")
    r.exact(resp,{"Id","StackId"},"create_response_shape")
    phase=r.phases(scope,candidate)[0];cid=resp["Id"]
    require(resp["StackId"]==stack_id and handoff.expected_changeset_id(scope,phase,cid),"created_changeset_id")
    unique_changeset(cfn,stack_id,cid,phase)
    template_read(cfn,stack_id,None,before)
    template_read(cfn,stack_id,cid,after)
    changes,meta,detail_hash=describe(cfn,scope,previous,candidate,stack,cid,phase,after)
    # Changeset may have been replaced, another one created, or stack changed
    # during readback. Re-observe all identity/status and exact changes.
    require(stack_read(cfn,scope,stack_id,before,role)==stack,"stack_changed_during_review")
    unique_changeset(cfn,stack_id,cid,phase)
    require(describe(cfn,scope,previous,candidate,stack,cid,phase,after)==(changes,meta,detail_hash),"changeset_changed_during_review")
    template_read(cfn,stack_id,cid,after)
    # Hash private facts; never return parameter values or raw resource
    # contexts. Full closure/sentinel/IAM readbacks remain independent gates.
    return {"state":"provider_changeset_review_only","aws_action_authorized":False,
            "scope_hash":r.canonical_hash(scope),"previous_hash":r.canonical_hash(previous),
            "candidate_hash":r.canonical_hash(candidate),"stack_id":stack_id,"stack_status":stack["stack_status"],
            "current_stack_role":role,"reviewed_change_set_id":cid,"reviewed_change_set_name":phase,
            "create_request_role_arn":req["RoleARN"],"create_request_template_url":req["TemplateURL"],
            "change_set_status":"CREATE_COMPLETE","change_set_execution_status":"AVAILABLE",
            "change_set_changes":changes,"template_shape_verified":True,"closed_parameters_verified":True,
            "private_provider_evidence_sha256":r.canonical_hash({"stack":stack,"changeset":meta,"detail_digest":detail_hash,"request":req,"response":resp}),
            "remaining_gates":["actual_endpoint_and_dispatch_closed","sentinel_and_inflight_and_uncertain_operations",
             "old_initial_authority_revoked_or_rotation_role_valid","immutable_IAM_and_rollback_readback",
             "independent_owner_approval_bound_to_exact_review_and_changeset","durable_execution_attempt_once"]}


def compare_approval(cfn,s3,scope,previous,candidate,stack_id,create_journal,*,first_handoff,now,
                     approved_changeset_id,approved_review_hash):
    """Re-read and compare against already authorized exact review, no execution."""
    result=inspect(cfn,s3,scope,previous,candidate,stack_id,create_journal,first_handoff=first_handoff,now=now)
    require(result["reviewed_change_set_id"]==approved_changeset_id and
            r.canonical_hash(result)==approved_review_hash,"approved_review_mismatch")
    return {"state":"approved_reference_matches_readback_only","aws_action_authorized":False,
            "review_hash":approved_review_hash,"changeset_id":approved_changeset_id,
            "remaining_gates":result["remaining_gates"]}
