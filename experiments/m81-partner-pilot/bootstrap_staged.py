"""Owner-run, independently gated fixed-version AssistantBridge bootstrap.

This is a candidate CLI; offline tests pass an explicit fake Owner. Do not run
on a real account without the separately reviewed pilot scope and approval.
The existing one-version provider/template is retained. No stage/route,
webhook, secret, actual CFN stack, general admin grant, or rotation role.
"""
from __future__ import annotations

import argparse
import base64
from contextlib import contextmanager
import fcntl
import hashlib
import json
import os
from pathlib import Path
import stat
from types import SimpleNamespace
import time

import bootstrap_owner as o
import bootstrap_policy as p

PLAN_KEYS={"schema","git_commit","stack","days","identity_mode","bundle","expected",
           "account","admin_arn","bucket","stage"}
HASH_KEYS={"template.json","iam-boundaries.json","partner-pilot.zip"}
VERSIONING_WAIT_SECONDS=900

def exact(obj,keys,error):
    o.need(type(obj) is dict and set(obj)==set(keys),error)

def canonical(obj):
    return json.dumps(obj,sort_keys=True,separators=(",",":")).encode()

def sha(obj):
    return hashlib.sha256(canonical(obj)).hexdigest()

def unique(pairs):
    result={}
    for k,v in pairs:
        o.need(k not in result,"duplicate private manifest field")
        result[k]=v
    return result

def private_file(path):
    o.need(path.is_file() and not path.is_symlink(),"private record missing or symlink")
    st=path.stat()
    o.need(st.st_uid==os.getuid() and stat.S_IMODE(st.st_mode)&0o077==0,
           "private record permission mismatch")

def read_json(path):
    private_file(path)
    return json.loads(path.read_text(encoding="utf-8"),object_pairs_hook=unique)

def sync_dir(directory):
    fd=os.open(directory,os.O_RDONLY|os.O_DIRECTORY)
    try: os.fsync(fd)
    finally: os.close(fd)

def sealed_write(path, obj):
    # Create-only; never overwrite positive or ambiguous state. A partial
    # record also blocks repetition. A private operator reconciles manually.
    data=canonical(obj)+b"\n"
    fd=os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL|os.O_NOFOLLOW,0o600)
    with os.fdopen(fd,"wb") as f:
        f.write(data);f.flush();os.fsync(f.fileno())
    sync_dir(path.parent)
    o.need(read_json(path)==obj,"private record readback mismatch")

def check_private_directory(directory):
    o.need(directory.is_dir() and not directory.is_symlink(),"private output missing or symlink")
    st=directory.stat()
    o.need(st.st_uid==os.getuid() and stat.S_IMODE(st.st_mode)&0o077==0,
           "private output directory must be owner-only")

@contextmanager
def locked(directory):
    check_private_directory(directory)
    fd=os.open(directory/"stage.lock",os.O_RDWR|os.O_CREAT|os.O_NOFOLLOW,0o600)
    try:
        o.need(stat.S_IMODE(os.fstat(fd).st_mode)&0o077==0 and os.fstat(fd).st_uid==os.getuid(),
               "private lock permissions")
        try: fcntl.flock(fd,fcntl.LOCK_EX|fcntl.LOCK_NB)
        except BlockingIOError: raise o.Stop("another stage is running")
        yield
    finally: os.close(fd)

def verify_plan(plan):
    exact(plan,PLAN_KEYS,"private plan schema")
    o.need(type(plan["schema"]) is int and plan["schema"]==1 and plan["stage"]=="preflight_done","preflight state")
    o.need(p.match(plan["git_commit"],r"[0-9a-f]{40}") and plan["git_commit"]!="0"*40,"fixed Git commit required")
    o.need(p.match(plan["stack"],r"assistant-bridge-p1-[a-z0-9][a-z0-9-]{7,11}"),"invalid stack")
    o.need(plan["bucket"]==plan["stack"]+"-artifacts","bucket name changed")
    o.need(type(plan["days"]) is int and 1<=plan["days"]<=7,"pilot duration")
    o.need(plan["identity_mode"] in ("cognito","external"),"identity mode")
    o.need(p.match(plan["account"],r"[0-9]{12}") and
           p.match(plan["admin_arn"],rf"arn:aws:iam::{plan['account']}:user/(?:[A-Za-z0-9+=,.@_-]+/)*admin"),"account scope")
    exact(plan["expected"],HASH_KEYS,"artifact hash fields")
    o.need(all(p.match(v,r"[0-9a-f]{64}") and v!="0"*64 for v in plan["expected"].values()),"artifact hashes")
    o.need(type(plan["bundle"]) is str and Path(plan["bundle"]).is_absolute(),"bundle path")
    return plan

def args_from(plan,directory):
    verify_plan(plan)
    return SimpleNamespace(bundle=Path(plan["bundle"]),output=directory,stack=plan["stack"],
        days=plan["days"],identity_mode=plan["identity_mode"],
        template_sha256=plan["expected"]["template.json"],
        boundary_sha256=plan["expected"]["iam-boundaries.json"],
        zip_sha256=plan["expected"]["partner-pilot.zip"])

def same_scope(plan,current):
    o.need(all(plan[k]==current[k] for k in ("account","admin_arn","stack","bucket")),"preflight scope changed")

def prepare(args,owner):
    """Read-only provider preflight; the directory must be fresh."""
    o.need(p.match(args.git_commit,r"[0-9a-f]{40}") and args.git_commit!="0"*40,"fixed Git commit required")
    current=o.inspect_initial(args,owner)
    plan=verify_plan({"schema":1,"git_commit":args.git_commit,"stack":args.stack,"days":args.days,
        "identity_mode":args.identity_mode,"bundle":str(args.bundle.resolve()),
        "expected":{"template.json":args.template_sha256,"iam-boundaries.json":args.boundary_sha256,
                    "partner-pilot.zip":args.zip_sha256},
        **{k:current[k] for k in ("account","admin_arn","bucket")},"stage":"preflight_done"})
    sealed_write(args.output/"plan.json",plan)
    owner.record("staged_preflight",plan_hash=sha(plan))
    print("PASS: read-only preflight. No AWS write. Review the private plan before closed-resource stage.")

def load_plan(directory):
    return verify_plan(read_json(directory/"plan.json"))

def no_attempt(directory,phase):
    o.need(not os.path.lexists(directory/(phase+".attempted.json")) and
           not os.path.lexists(directory/(phase+".verified.json")),
           "stage already attempted or complete; do not retry; reconcile exact state")

def authorize(plan,word,ask):
    print("Pilot: "+plan["stack"]+"; maximum "+str(plan["days"])+" days, Tokyo, dedicated account scope.")
    # Exact gate is independent per mutation stage; no bare Yes or inherited
    # approval. Real owner sees the scope on-screen.
    o.need(ask("Confirm reviewed owner approval + root MFA: type "+word+" "+plan["stack"]+": ")==
           word+" "+plan["stack"],"not approved")

def checked_physical(directory,plan,*,now):
    marker=read_json(directory/"closed.verified.json")
    exact(marker,{"stage","plan_hash","physical_hash","verified_epoch","artifacts_not_before"},"closed receipt schema")
    o.need(marker["stage"]=="closed_verified" and marker["plan_hash"]==sha(plan),"closed receipt scope")
    b=read_json(directory/"physical.json")
    expected={"account","admin_arn","stack","api_id","bucket","start","end","zip_sha256"}
    if plan["identity_mode"]=="cognito": expected.add("pool_id")
    exact(b,expected,"physical fields")
    # Shared validation requires a syntactically valid artifact version;
    # the dummy value is never stored or sent to AWS and is not a fact.
    p.validate({**b,"zip_version":"not-yet-staged"},False)
    same_scope(plan,b)
    o.need(marker["physical_hash"]==sha(b) and b["zip_sha256"]==plan["expected"]["partner-pilot.zip"],
           "physical binding changed")
    v=marker["verified_epoch"];not_before=marker["artifacts_not_before"]
    o.need(type(v) is int and type(not_before) is int and b["start"]<=v<b["end"] and
           not_before==v+VERSIONING_WAIT_SECONDS and v<=now<b["end"] and
           b["end"]-b["start"]==plan["days"]*p.DAY,"pilot or versioning window changed")
    return b,not_before

def checked_binding(directory,plan,*,now):
    physical,not_before=checked_physical(directory,plan,now=now)
    marker=read_json(directory/"artifacts.verified.json")
    exact(marker,{"stage","plan_hash","physical_hash","binding_hash"},"artifact receipt schema")
    o.need(marker["stage"]=="artifacts_verified" and marker["plan_hash"]==sha(plan) and
           marker["physical_hash"]==sha(physical) and now>=not_before,"artifact receipt scope")
    b=read_json(directory/"binding.json")
    p.validate(b)
    exact(b,set(physical)|{"zip_version","template_sha256","template_version"},"binding fields")
    o.need(all(b[k]==v for k,v in physical.items()) and marker["binding_hash"]==sha(b),
           "binding changed")
    return b

def verify_bucket(owner,b):
    args=("--bucket",b["bucket"],"--expected-bucket-owner",b["account"])
    block=owner.call("stage_bucket_block_read","s3api","get-public-access-block",*args)["PublicAccessBlockConfiguration"]
    region=owner.call("stage_bucket_region","s3api","get-bucket-location",*args).get("LocationConstraint")
    version=owner.call("stage_bucket_versioning","s3api","get-bucket-versioning",*args).get("Status")
    ownership=owner.call("stage_bucket_ownership","s3api","get-bucket-ownership-controls",*args)
    rules=ownership.get("OwnershipControls",{}).get("Rules",[])
    encryption=owner.call("stage_bucket_encryption","s3api","get-bucket-encryption",*args)
    enc=encryption.get("ServerSideEncryptionConfiguration",{}).get("Rules",[])
    o.need(block=={"BlockPublicAcls":True,"IgnorePublicAcls":True,"BlockPublicPolicy":True,"RestrictPublicBuckets":True}
           and region==p.REGION and version=="Enabled" and rules==[{"ObjectOwnership":"BucketOwnerEnforced"}]
           and len(enc)==1 and enc[0].get("ApplyServerSideEncryptionByDefault",{}).get("SSEAlgorithm")=="AES256",
           "bucket guard changed")

def verify_exact_version(owner,b,key,version,path,label):
    private=path.read_bytes()
    checksum=base64.b64encode(hashlib.sha256(private).digest()).decode("ascii")
    head=owner.call(label,"s3api","head-object","--bucket",b["bucket"],"--key",key,
                "--version-id",version,"--checksum-mode","ENABLED","--expected-bucket-owner",b["account"])
    o.need(head.get("VersionId")==version and head.get("ChecksumSHA256")==checksum
           and head.get("ContentLength")==len(private),"artifact exact version readback changed")

def verify_physical(owner,plan,b):
    o.verify_api(owner,b["stack"],b["api_id"])
    if plan["identity_mode"]=="cognito":
        o.verify_identity(owner,b["stack"],b["pool_id"])
        for api,key,limit in (("list-user-pool-clients","UserPoolClients",("--max-results","60")),
                              ("list-users","Users",("--limit","60")),
                              ("list-resource-servers","ResourceServers",("--max-results","50"))):
            result=owner.call("stage_pool_empty_"+key,"cognito-idp",api,"--user-pool-id",b["pool_id"],*limit,"--no-paginate")
            o.need(type(result.get(key)) is list and not result[key] and not result.get("NextToken") and not result.get("PaginationToken"),
                   "closed identity contains children or pagination unknown")
    verify_bucket(owner,b)

def verify_closed_state(owner,plan,b,files,directory):
    verify_physical(owner,plan,b)
    n=p.names(b)
    rendered=directory/"deployment-template.json"
    private_file(rendered)
    o.need(p.digest(rendered)==b["template_sha256"],"template byte digest changed")
    expected=p.render_template(json.loads(files["template.json"].read_text()),b)
    o.need(read_json(rendered)==expected,"template bound values changed")
    verify_exact_version(owner,b,n["zipkey"],b["zip_version"],files["partner-pilot.zip"],"stage_zip_readback")
    verify_exact_version(owner,b,n["tplkey"],b["template_version"],rendered,"stage_template_readback")

def closed(directory,owner,ask=input):
    plan=load_plan(directory);no_attempt(directory,"closed")
    o.need(not any(os.path.lexists(directory/name) for name in ("physical.json","binding.json","deployment-template.json")),
           "unexpected existing closed-stage output; do not overwrite")
    args=args_from(plan,directory)
    current=o.inspect_initial(args,owner)
    same_scope(plan,current)
    authorize(plan,"CREATE-CLOSED",ask)
    sealed_write(directory/"closed.attempted.json",{"stage":"closed_attempted","plan_hash":sha(plan)})
    b=o.create_closed_stage(args,owner,current)
    verify_physical(owner,plan,b)
    sealed_write(directory/"physical.json",b)
    # AWS recommends waiting 15 minutes after first enabling versioning
    # before an object PUT or DELETE. Use the later verified time, never a
    # guessed preflight or local file modification time.
    verified=int(time.time())
    not_before=verified+VERSIONING_WAIT_SECONDS
    sealed_write(directory/"closed.verified.json",{"stage":"closed_verified","plan_hash":sha(plan),
        "physical_hash":sha(b),"verified_epoch":verified,"artifacts_not_before":not_before})
    owner.record("staged_closed",plan_hash=sha(plan),physical_hash=sha(b),artifacts_not_before=p.iso(not_before))
    print("PASS: physical closed resources verified; NO artifacts or IAM grants.")
    print("Next artifact stage not before UTC "+p.iso(not_before)+" (S3 versioning propagation).")

def artifacts(directory,owner,ask=input):
    plan=load_plan(directory);no_attempt(directory,"artifacts")
    o.need(not any(os.path.lexists(directory/name) for name in ("binding.json","deployment-template.json")),
           "unexpected existing artifact-stage output")
    physical,not_before=checked_physical(directory,plan,now=int(time.time()))
    o.need(int(time.time())>=not_before,"S3 versioning wait; retry this read-only gate after UTC "+p.iso(not_before))
    args=args_from(plan,directory)
    files=o.local_artifacts(args.bundle,plan["expected"])
    account,admin=o.preflight(owner)
    o.need(account==plan["account"] and admin==plan["admin_arn"],"root/admin scope changed")
    suffixes=o.check_iam_collisions(owner,plan["stack"],plan["identity_mode"])
    verify_physical(owner,plan,physical)
    versions=owner.call("stage_empty_bucket","s3api","list-object-versions","--bucket",physical["bucket"],
                        "--expected-bucket-owner",physical["account"],"--no-paginate","--max-keys","1")
    o.need(not versions.get("Versions") and not versions.get("DeleteMarkers") and versions.get("IsTruncated") is False
           and not versions.get("NextToken") and not versions.get("NextKeyMarker"),"bucket contains unexpected object versions")
    current={"files":files,"account":account,"admin_arn":admin,"stack":plan["stack"],
             "bucket":plan["bucket"],"suffixes":suffixes}
    authorize(plan,"STAGE-ARTIFACTS",ask)
    o.need(not_before<=int(time.time())<physical["end"],"pilot window changed after confirmation")
    sealed_write(directory/"artifacts.attempted.json",{"stage":"artifacts_attempted","plan_hash":sha(plan),"physical_hash":sha(physical)})
    b=o.stage_artifacts(args,owner,current,physical)
    verify_closed_state(owner,plan,b,files,directory)
    sealed_write(directory/"artifacts.verified.json",{"stage":"artifacts_verified","plan_hash":sha(plan),
                 "physical_hash":sha(physical),"binding_hash":sha(b)})
    owner.record("staged_artifacts",plan_hash=sha(plan),binding_hash=sha(b))
    print("PASS: exact artifact versions verified; NO IAM grants.")

def delegate(directory,owner,ask=input):
    plan=load_plan(directory);no_attempt(directory,"delegation")
    b=checked_binding(directory,plan,now=int(time.time()))
    args=args_from(plan,directory)
    files=o.local_artifacts(args.bundle,plan["expected"])
    account,admin=o.preflight(owner)
    o.need(account==plan["account"] and admin==plan["admin_arn"],"root/admin scope changed")
    suffixes=o.check_iam_collisions(owner,plan["stack"],plan["identity_mode"])
    verify_closed_state(owner,plan,b,files,directory)
    current={"files":files,"account":account,"admin_arn":admin,"stack":plan["stack"],
             "bucket":plan["bucket"],"suffixes":suffixes}
    policies=p.make_policies(b,json.loads(files["iam-boundaries.json"].read_text()))
    o.need(not any(os.path.lexists(directory/(name+".json")) for name in policies),
           "unexpected existing delegation output; do not overwrite")
    authorize(plan,"DELEGATE",ask)
    o.need(b["start"]<=int(time.time())<b["end"],"pilot window changed after confirmation")
    sealed_write(directory/"delegation.attempted.json",{"stage":"delegation_attempted","plan_hash":sha(plan),"binding_hash":sha(b)})
    o.delegate_stage(args,owner,current,b)
    sealed_write(directory/"delegation.verified.json",{"stage":"delegation_verified","plan_hash":sha(plan),"binding_hash":sha(b)})
    owner.record("staged_delegation",plan_hash=sha(plan),binding_hash=sha(b))
    print("PASS: finite delegation verified. No actual CloudFormation stack, route, secret or dispatch.")

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    sub=parser.add_subparsers(dest="stage",required=True)
    pre=sub.add_parser("preflight")
    pre.add_argument("--bundle",type=Path,required=True);pre.add_argument("--output",type=Path,required=True)
    pre.add_argument("--git-commit",required=True);pre.add_argument("--stack",required=True)
    pre.add_argument("--days",type=int,choices=range(1,8),required=True)
    pre.add_argument("--identity-mode",choices=("cognito","external"),required=True)
    for flag in ("template-sha256","boundary-sha256","zip-sha256"):pre.add_argument("--"+flag,required=True)
    for name in ("closed","artifacts","delegate"):
        cmd=sub.add_parser(name);cmd.add_argument("--output",type=Path,required=True)
    args=parser.parse_args()
    os.umask(0o077)
    try:
        # Existing output must be the exact private plan directory, no auto
        # adoption, no symlink path supplied to the CLI.
        o.need(not args.output.is_symlink(),"output symlink")
        args.output=args.output.resolve()
        if args.stage=="preflight":
            args.output.mkdir(mode=0o700,parents=False,exist_ok=False)
        with locked(args.output):
            journal=args.output/"private-journal.jsonl"
            if journal.exists():private_file(journal)
            owner=o.Owner(journal)
            if args.stage=="preflight":prepare(args,owner)
            elif args.stage=="closed":closed(args.output,owner)
            elif args.stage=="artifacts":artifacts(args.output,owner)
            else:delegate(args.output,owner)
    except (o.Stop,ValueError,KeyError,TypeError,OSError,KeyboardInterrupt) as error:
        print("STOP: "+str(error) if isinstance(error,o.Stop) else "STOP: unexpected state; do not retry")
        print("Read the private stage and per-call journal. Observe exact residual state; no automatic resume.")
        raise SystemExit(1)

if __name__=="__main__":main()
