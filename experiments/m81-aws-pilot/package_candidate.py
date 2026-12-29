"""Offline Lambda ZIP builder. Require an independently installed exact-pinned
Python SDK target directory; no network, credentials, SDK calls or upload.
"""
from __future__ import annotations
import argparse, base64, hashlib, importlib.metadata as md, io, re, zipfile
from pathlib import Path, PurePosixPath
SOURCE = Path(__file__).resolve().parent
MEMBERS = ("event_store.py", "events.py", "ledger.py", "receiver.py", "safe_webhook.py", "signing.py")
PINS = {"boto3":"1.45.9","botocore":"1.45.9","jmespath":"1.1.0",
        "python-dateutil":"4.0.0","s3transfer":"0.19.5","tzdata":"2026.6","urllib3":"2.8.1"}

def normalized(name):
    return re.sub(r"[-_.]+","-",name).lower()

def pinned_requirements(path):
    pins = {}
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#"): continue
        match = re.fullmatch(r"([A-Za-z0-9_.-]+)==([A-Za-z0-9.]+)",line)
        if not match: raise ValueError("requirements must use exact pins only")
        name, version = match.groups()
        name = normalized(name)
        if name in pins: raise ValueError("duplicate requirement")
        pins[name] = version
    if pins != PINS: raise ValueError("SDK closure does not match reviewed pins")

def is_cache(name):
    return "__pycache__" in PurePosixPath(name).parts or name.endswith((".pyc",".pyo"))

def dependencies(root: Path):
    """Copy only RECORD-owned, hash-verified pure-Python wheel files.
    Skip interpreter caches and entrypoint scripts (never needed by Lambda).
    """
    root = root.resolve()
    if not root.is_dir(): raise ValueError("missing dependency directory")
    distributions = list(md.distributions(path=[str(root)]))
    actual = [(normalized(d.metadata["Name"]),d.version) for d in distributions]
    if len(actual) != len(PINS) or dict(actual) != PINS:
        raise ValueError("dependency metadata must match all reviewed exact pins, with no extras")
    included = {}
    for dist in distributions:
        wheel = dist.read_text("WHEEL") or ""
        tags = [line.split(": ",1)[1] for line in wheel.splitlines() if line.startswith("Tag: ")]
        if not tags or any(not tag.endswith("-none-any") for tag in tags):
            raise ValueError("Lambda candidate only accepts pure-Python wheel dependencies")
        if dist.files is None: raise ValueError("missing RECORD")
        for file in dist.files:
            name = str(file).replace("\\","/")
            parts = PurePosixPath(name).parts
            if is_cache(name): continue
            # pip --target relocates entrypoint scripts to bin. They are
            # unnecessary for Lambda imports and are never packaged.
            if parts and parts[0]=="bin": continue
            if ".." in parts:
                if len(parts)>=2 and parts[-2]=="bin" and all(x==".." for x in parts[:-2]):
                    continue
                raise ValueError("unsafe RECORD relative path")
            if not parts or PurePosixPath(name).is_absolute() or ":" in name:
                raise ValueError("unsafe RECORD path")
            path = root.joinpath(*parts)
            if not path.is_file() or path.is_symlink() or path.resolve()!=path:
                raise ValueError("missing file or dependency symlink: "+name)
            if name.lower().endswith((".so",".pyd",".dll",".dylib",".exe")):
                raise ValueError("native dependency not verified for arm64")
            data = path.read_bytes()
            if file.hash is not None:
                if file.hash.mode!="sha256": raise ValueError("unsupported RECORD hash")
                actual_hash = base64.urlsafe_b64encode(hashlib.sha256(data).digest()).decode().rstrip("=")
                if actual_hash!=file.hash.value or file.size!=len(data):
                    raise ValueError("RECORD mismatch: "+name)
            elif not name.endswith(".dist-info/RECORD"):
                raise ValueError("non-RECORD file without integrity hash: "+name)
            if name in included: raise ValueError("duplicate archive member: "+name)
            included[name]=data
    # All ordinary runtime files must be covered by exactly one pinned RECORD.
    for file in root.rglob("*"):
        name=file.relative_to(root).as_posix()
        if file.is_symlink(): raise ValueError("dependency directory contains symlink")
        if file.is_file() and not is_cache(name) and not name.startswith("bin/") and name not in included:
            raise ValueError("untracked dependency file: "+name)
    return included

def build(source: Path, output_dir: Path, dependency_root: Path):
    pinned_requirements(source/"requirements.txt")
    files=dependencies(dependency_root)
    for name in MEMBERS:
        path=source/name
        if path.is_symlink() or not path.is_file() or name in files:
            raise ValueError("expected unique ordinary source file: "+name)
        data=path.read_bytes()
        compile(data,name,"exec")
        files[name]=data
    output=io.BytesIO()
    with zipfile.ZipFile(output,"w",compression=zipfile.ZIP_DEFLATED,compresslevel=9) as archive:
        for name,data in sorted(files.items()):
            info=zipfile.ZipInfo(name,date_time=(1980,1,1,0,0,0))
            info.create_system=3
            info.external_attr=0o100644<<16
            archive.writestr(info,data,compress_type=zipfile.ZIP_DEFLATED,compresslevel=9)
    data=output.getvalue()
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        if archive.namelist()!=sorted(files) or archive.testzip() is not None:
            raise ValueError("zip inventory or CRC mismatch")
    digest=hashlib.sha256(data).hexdigest()
    output_dir.mkdir(parents=True,exist_ok=True)
    result=output_dir/(digest+".zip")
    try:
        with result.open("xb") as f:f.write(data)
    except FileExistsError:
        if result.is_symlink() or result.read_bytes()!=data:
            raise ValueError("existing artifact conflict (not overwritten)")
    return result,digest

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--output-dir",type=Path,required=True)
    p.add_argument("--dependencies",type=Path,required=True)
    a=p.parse_args()
    path,digest=build(SOURCE,a.output_dir.resolve(),a.dependencies.resolve())
    print("Local artifact:",path)
    print("SHA-256:",digest)
    print("Proposed artifact key (not uploaded): m81-pilot/"+path.name)

if __name__=="__main__":main()
