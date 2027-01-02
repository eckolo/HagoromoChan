#!/usr/bin/env python3
"""Offline deterministic staged-bootstrap handoff builder; no AWS or network."""
import argparse, hashlib, io, os, stat, zipfile
from pathlib import Path

SOURCE = "7197b1f14f9570c1f57bb309b92a38f877385c05"
OLD_HANDOFF = "4f4e53bfd25a53ed58bffe20cc367f23af6d8cb359eb6a1eae66100cb91faab5"
LAMBDA_ZIP = "fa39cf5540a5a08cd17d58a38137c29e81910e2e7b0c00607eb41f960ce6d3a9"
SOURCE_BLOBS = {
  "BOOTSTRAP-STAGED.md": "3149d28dea9eaf03ecc735c8e1420c55c3aaa996",
  "IAC-OPERATIONS.md": "0a15daf58cae984038c3d834ac508c6b6c3e201d",
  "RELEASE-AUTHORITY.md": "478f4e5a9e7fffb5867019aa2271c6026b181487",
  "bootstrap_owner.py": "19ef881ccac5127766594256b64270ea811d6df5",
  "bootstrap_staged.py": "82b6cf5857ce6a93307ad78eca0ca17cbdb3f740",
  "bootstrap_policy.py": "c8395cc5e5a1680c7229de216bce5745bfb9f3a2",
  "prepare_operator.py": "96d1737e109251a175d7fa725ed18fac39de849b",
  "template.json": "835c101d101c713b2575b0fe30d0764a3af2bd44",
  "iam-boundaries.json": "259c48c15768e656844b06b5f7fc4533cced2769"
}
NOTICE = """AssistantBridge staged bootstrap / offline candidate
Source revision: 7197b1f14f9570c1f57bb309b92a38f877385c05
Read BOOTSTRAP-STAGED.md first. Verify the outer SHA-256 separately and
run sha256sum -c SHA256SUMS.txt after extraction. Do not run any AWS
operation until explicitly approved; preflight only reads AWS metadata.
Do not invoke bootstrap_owner.py directly or reuse the old one-shot
handoff instructions. Only the original pinned Lambda ZIP, template
and IAM boundary are reused from that handoff; the staged scripts are
Git-fixed. Never send account IDs, secrets, or private plan journals in chat.
This package is offline-verified, not an actual AWS deployment, and does not
implement future release rotation or cleanup authorization.
"""

def digest(data):
    return hashlib.sha256(data).hexdigest()

def gitblob(data):
    return hashlib.sha1(b"blob "+str(len(data)).encode()+b"\x00"+data).hexdigest()

def build(source_dir: Path, old_handoff: Path):
    files = {}
    for name, expected in SOURCE_BLOBS.items():
        p = source_dir / name
        if not p.is_file() or p.is_symlink():
            raise ValueError("missing fixed source: "+name)
        data = p.read_bytes()
        if gitblob(data) != expected:
            raise ValueError("wrong fixed source: "+name)
        files[name] = data
    old = old_handoff.read_bytes()
    if len(old) != 18087100 or digest(old) != OLD_HANDOFF:
        raise ValueError("wrong old handoff")
    with zipfile.ZipFile(io.BytesIO(old)) as z:
        if z.testzip() is not None:
            raise ValueError("old archive CRC")
        for name in ("partner-pilot.zip","template.json","iam-boundaries.json"):
            if len([i for i in z.infolist() if i.filename == name]) != 1:
                raise ValueError("ambiguous old member: "+name)
        payload = z.read("partner-pilot.zip")
        if len(payload) != 18554365 or digest(payload) != LAMBDA_ZIP:
            raise ValueError("wrong Lambda ZIP")
        for name in ("template.json","iam-boundaries.json"):
            if z.read(name) != files[name]:
                raise ValueError("existing artifact differs: "+name)
    files["partner-pilot.zip"] = payload
    files["GIT_REVISION.txt"] = (SOURCE+"\n").encode()
    files["PACKAGE-README.txt"] = NOTICE.encode()
    files["SHA256SUMS.txt"] = ("".join(digest(v)+"  "+k+"\n" for k,v in sorted(files.items()))).encode()
    result = io.BytesIO()
    with zipfile.ZipFile(result,"w",compression=zipfile.ZIP_STORED) as z:
        for name,data in sorted(files.items()):
            info=zipfile.ZipInfo(name,date_time=(1980,1,1,0,0,0))
            info.create_system=3
            info.external_attr=(stat.S_IFREG|0o644)<<16
            info.compress_type=zipfile.ZIP_STORED
            z.writestr(info,data)
    return result.getvalue()

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("--source-dir",type=Path,required=True)
    parser.add_argument("--old-handoff",type=Path,required=True)
    parser.add_argument("--output",type=Path,required=True)
    args=parser.parse_args()
    data=build(args.source_dir,args.old_handoff)
    with args.output.open("xb") as f:
        f.write(data);f.flush();os.fsync(f.fileno())
    print(digest(data),len(data))

if __name__ == "__main__":
    main()
