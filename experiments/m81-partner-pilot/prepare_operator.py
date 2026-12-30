"""Generate only local CFN parameters and shell-safe exact binding variables.
No AWS calls, token, secret or password inputs. Identity subject IDs are private
non-secret values supplied by the owner, never bearer tokens.
"""
from __future__ import annotations
import argparse
import json
from pathlib import Path
import re
import shlex
from urllib.parse import urlsplit
import bootstrap_policy as p

PHASE_VALUES={"initial":("NO","NO","NO"),"metadata":("YES","NO","NO"),
              "ingress":("YES","YES","NO"),"dispatch":("YES","YES","YES"),
              "close":("NO","NO","NO")}
def make_parameters(b,auth,phase):
    p.validate(b);n=p.names(b)
    p.require(phase in PHASE_VALUES,"invalid_phase")
    base={"FeedId":b["stack"],"PilotStartEpoch":b["start"],"PilotEndEpoch":b["end"],
          "ArtifactBucket":b["bucket"],"ArtifactKey":n["zipkey"],"ArtifactVersion":b["zip_version"],"ApiId":b["api_id"],
          "PilotApproved":"YES","MetadataEnabled":PHASE_VALUES[phase][0],
          "IngressEnabled":PHASE_VALUES[phase][1],"DispatchEnabled":PHASE_VALUES[phase][2]}
    if b.get("pool_id"):
        p.require(set(auth)=={"DotSubject","BotSubject"},"Cognito requires only two owner-read subject IDs")
        for role,tag in (("dot","Dot"),("bot","Bot")):
            base[tag+"Issuer"]=f"https://cognito-idp.{p.REGION}.amazonaws.com/{b['pool_id']}"
            base[tag+"Audience"]=n["url"]+"/mcp/"+role
            base[tag+"Scope"]=n["url"]+"/mcp/"+role+"/operate"
            base[tag+"Subject"]=auth[tag+"Subject"]
    else:
        fields={tag+x for tag in ("Dot","Bot") for x in ("Issuer","Subject","Scope")}
        p.require(set(auth)==fields,"external provider requires only issuer/subject/scope metadata")
        base.update(auth)
        for role,tag in (("dot","Dot"),("bot","Bot")): base[tag+"Audience"]=n["url"]+"/mcp/"+role
    for tag in ("Dot","Bot"):
        for key in ("Subject","Scope"):
            p.require(p.match(base[tag+key],r"[^\s,]{1,128}" if key=="Scope" else r"[^\s,]{1,512}"),"identity_metadata_invalid")
        iss=urlsplit(base[tag+"Issuer"])
        p.require(iss.scheme=="https" and iss.hostname and not iss.query and not iss.fragment and not iss.username and not iss.password,"issuer_invalid")
    p.require(all(base["Dot"+x]!=base["Bot"+x] for x in ("Subject","Scope","Audience")),"same_role_claims")
    return [{"ParameterKey":k,"ParameterValue":str(v)} for k,v in base.items()]

def shell_env(b):
    p.validate(b);n=p.names(b)
    values={"STACK":b["stack"],"API_ID":b["api_id"],"BUCKET":b["bucket"],"ZIP_KEY":n["zipkey"],"ZIP_VERSION":b["zip_version"],
            "TEMPLATE_KEY":n["tplkey"],"TEMPLATE_VERSION":b["template_version"],"TEMPLATE_URL":n["tplurl"],
            "CFN_ROLE":n["cfrole"],"POOL_ID":b.get("pool_id") or "","WEBHOOK_PARAMETER":"/assistant-bridge/"+b["stack"]+"/webhook",
            "TRIAL_END":p.iso(b["end"])}
    lines=[k+"="+shlex.quote(str(v)) for k,v in values.items()]
    for k,arns in (("DEPLOYMENT_POLICIES",list(n["deployment_policies"].values())),
                   ("BOUNDARY_POLICIES",list(n["bounds"].values())),
                   ("OPERATOR_GRANTS",[v for k,v in n["grants"].items() if k!="operator-cleanup"]+[n["grants"]["operator-cleanup"]])):
        lines.append(k+"=("+" ".join(shlex.quote(v) for v in arns)+")")
    return "\n".join(lines)+"\n"

def main():
    a=argparse.ArgumentParser(description=__doc__)
    a.add_argument("--binding",type=Path,required=True)
    a.add_argument("--auth",type=Path,required=True)
    a.add_argument("--output",type=Path,required=True)
    args=a.parse_args()
    b=json.loads(args.binding.read_text()); auth=json.loads(args.auth.read_text())
    args.output.mkdir(mode=0o700,parents=False,exist_ok=False)
    for phase in PHASE_VALUES:
        p.write(args.output/("parameters-"+phase+".json"),make_parameters(b,auth,phase))
    (args.output/"private-operator.env").write_text(shell_env(b),encoding="utf-8")
    print("Prepared private exact parameters/env. No AWS request or secret.")
if __name__=="__main__":main()
