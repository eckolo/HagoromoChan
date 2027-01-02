"""AWS-native build-only candidate. No AWS SDK calls, publish, or deployment.
Pipeline revision inputs are correlation evidence, not release authorization.
"""
from __future__ import annotations
import argparse
import base64
import csv
import io
import zipfile
import hashlib
import json
import os
import re
import sys
import tempfile
import uuid
from pathlib import Path, PurePosixPath

import package_candidate

REPOSITORY = "eckolo/HagoromoChan"
SHA = re.compile(r"[0-9a-f]{40}\Z")
FILES = (
    "ledger.py", "receiver.py", "webhook.py", "requirements.txt",
    "package_candidate.py", "template.json", "iam-boundaries.json",
    "bootstrap_policy.py", "bootstrap_owner.py", "prepare_operator.py",
    "release_authority.py", "release_ceiling.py", "release_handoff.py",
    "bootstrap_staged.py", "test_bootstrap.py", "test_release_authority.py",
    "test_release_ceiling.py", "test_release_handoff.py", "test_bootstrap_staged.py",
    "native_ci.py", "test_native_ci.py", "native_ci_permissions.py", "native-ci-template.json",
)
SOURCE = Path(__file__).resolve().parent

def identity(env):
    keys = ("M81_EXPECTED_COMMIT", "M81_SOURCE_COMMIT", "CODEBUILD_RESOLVED_SOURCE_VERSION")
    values = [env.get(k) for k in keys]
    if not all(isinstance(x, str) and SHA.fullmatch(x) for x in values) or len(set(values)) != 1:
        raise ValueError("fixed source revision mismatch or missing explicit expected commit")
    if env.get("M81_SOURCE_REPOSITORY") != REPOSITORY:
        raise ValueError("source repository mismatch")
    execution = env.get("M81_PIPELINE_EXECUTION_ID")
    try:
        if not isinstance(execution, str) or str(uuid.UUID(execution)) != execution or uuid.UUID(execution).int == 0:
            raise ValueError
    except (ValueError, AttributeError):
        raise ValueError("invalid pipeline execution identity") from None
    return {"repository": REPOSITORY, "git_commit": values[0], "pipeline_execution_id": execution}

def sha256(data):
    return hashlib.sha256(data).hexdigest()

def source_inventory(source):
    result = {}
    for name in FILES:
        path = source / name
        if path.is_symlink() or not path.is_file():
            raise ValueError("missing ordinary source input: " + name)
        result[name] = sha256(path.read_bytes())
    return result

def canonical_archive(raw):
    """Repackage verified builder output without interpreter-path-dependent
    metadata for omitted wheel entrypoints/caches. Never alter runtime files.
    ZIP_STORED avoids cross-zlib compression bytes. The old pilot is untouched.
    """
    with zipfile.ZipFile(io.BytesIO(raw)) as z:
        names = z.namelist()
        if len(names) != len(set(names)) or z.testzip() is not None:
            raise ValueError("non-unique or damaged input archive")
        data = {}
        for name in names:
            parts = PurePosixPath(name).parts
            if not parts or PurePosixPath(name).is_absolute() or ".." in parts or "\\" in name:
                raise ValueError("unsafe input member")
            data[name] = z.read(name)
    for name in sorted(data):
        if not name.endswith(".dist-info/RECORD"):
            continue
        rows = list(csv.reader(io.StringIO(data[name].decode("utf-8"), newline="")))
        kept = []
        seen = set()
        for row in rows:
            if len(row) != 3 or row[0] in seen:
                raise ValueError("invalid dependency RECORD row")
            path, digest, size = row
            seen.add(path)
            parts = PurePosixPath(path).parts
            if path not in data:
                # Exactly the same intentional exclusions as the verified
                # original package builder, not arbitrary missing runtime data.
                if package_candidate.is_cache(path) or (
                    parts and parts[0] == "bin"
                ) or (len(parts) >= 2 and parts[-2] == "bin"
                      and all(x == ".." for x in parts[:-2])):
                    continue
                raise ValueError("missing runtime RECORD member")
            if path == name:
                if digest or size:
                    raise ValueError("RECORD must not hash itself")
            else:
                actual = base64.urlsafe_b64encode(hashlib.sha256(data[path]).digest()).decode().rstrip("=")
                if digest != "sha256=" + actual or size != str(len(data[path])):
                    raise ValueError("runtime RECORD mismatch")
            kept.append(row)
        if [row[0] for row in kept].count(name) != 1:
            raise ValueError("RECORD self row missing")
        buf = io.StringIO(newline="")
        csv.writer(buf, lineterminator="\n").writerows(sorted(kept))
        data[name] = buf.getvalue().encode("utf-8")
    output = io.BytesIO()
    with zipfile.ZipFile(output, "w", compression=zipfile.ZIP_STORED) as z:
        for name, content in sorted(data.items()):
            info = zipfile.ZipInfo(name, date_time=(1980,1,1,0,0,0))
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            z.writestr(info,content,compress_type=zipfile.ZIP_STORED)
    result = output.getvalue()
    with zipfile.ZipFile(io.BytesIO(result)) as z:
        if z.namelist() != sorted(data) or z.testzip() is not None:
            raise ValueError("canonical archive readback mismatch")
    return result

def canonical_build(source, output, dependencies):
    path, digest = package_candidate.build(source, output, dependencies)
    raw = path.read_bytes()
    if sha256(raw) != digest:
        raise ValueError("original builder digest mismatch")
    result = canonical_archive(raw)
    dest = output / "canonical-candidate.zip"
    with dest.open("xb") as f:
        f.write(result)
    return dest, sha256(result)

def build_candidate(source, dependencies, output, env, builder=canonical_build):
    source = source.resolve()
    dependencies = dependencies.resolve()
    revision = identity(env)
    before = source_inventory(source)
    # A prior run, even a partial one, is never overwritten.
    if output.exists() or output.is_symlink():
        raise ValueError("output already exists")
    with tempfile.TemporaryDirectory(prefix="m81-native-build-") as temp:
        root = Path(temp)
        a, a_digest = builder(source, root / "first", dependencies)
        b, b_digest = builder(source, root / "second", dependencies)
        raw = a.read_bytes()
        if not raw or a_digest != sha256(raw) or b_digest != a_digest or b.read_bytes() != raw:
            raise ValueError("independent build bytes differ")
        if before != source_inventory(source):
            raise ValueError("source inputs changed during build")
        manifest = {
            "schema_version": 1, **revision,
            "state": "build_candidate_only",
            "aws_action_authorized": False,
            "artifact": {"name": "candidate.zip", "bytes": len(raw), "sha256": a_digest},
            "source_sha256": before,
            "python_version": sys.version.split()[0],
            "reproducible_two_builds": True,
        }
        output.mkdir(mode=0o700, parents=False, exist_ok=False)
        with (output / "candidate.zip").open("xb") as f:
            f.write(raw)
        with (output / "candidate.json").open("x", encoding="utf-8", newline="\n") as f:
            json.dump(manifest, f, ensure_ascii=False, sort_keys=True, indent=2)
            f.write("\n")
        # Exact readback only; no artifact can be used as an approval.
        if sha256((output / "candidate.zip").read_bytes()) != a_digest:
            raise ValueError("candidate output readback mismatch")
    return manifest

def verify_candidate(manifest, artifact_bytes, expected, source_hashes, artifact_sha256):
    """Pure registrar input check; expected facts must come from trusted
    provider observations/review, not the candidate's own manifest.
    This function cannot authorize a release or mutate AWS.
    """
    if type(manifest) is not dict or set(manifest) != {
        "schema_version", "repository", "git_commit", "pipeline_execution_id",
        "state", "aws_action_authorized", "artifact", "source_sha256",
        "python_version", "reproducible_two_builds",
    }:
        raise ValueError("unexpected candidate schema")
    if (manifest["schema_version"] != 1
            or type(manifest["schema_version"]) is not int
            or manifest["state"] != "build_candidate_only"
            or manifest["aws_action_authorized"] is not False
            or manifest["reproducible_two_builds"] is not True
            or type(manifest["python_version"]) is not str
            or not re.fullmatch(r"3\.12\.[0-9]+",manifest["python_version"])):
        raise ValueError("not a verified build candidate")
    if set(expected) != {"repository", "git_commit", "pipeline_execution_id"}:
        raise ValueError("invalid trusted identity")
    expected_env = {
        "M81_SOURCE_REPOSITORY": expected["repository"],
        "M81_EXPECTED_COMMIT": expected["git_commit"],
        "M81_SOURCE_COMMIT": expected["git_commit"],
        "CODEBUILD_RESOLVED_SOURCE_VERSION": expected["git_commit"],
        "M81_PIPELINE_EXECUTION_ID": expected["pipeline_execution_id"],
    }
    if identity(expected_env) != expected or any(manifest[k] != v for k,v in expected.items()):
        raise ValueError("candidate identity differs from trusted observation")
    if (set(source_hashes) != set(FILES)
            or not all(type(v) is str and re.fullmatch(r"[0-9a-f]{64}", v) for v in source_hashes.values())
            or manifest["source_sha256"] != source_hashes):
        raise ValueError("source digest differs from trusted Git file inventory")
    if type(artifact_bytes) is not bytes or not artifact_bytes or not re.fullmatch(r"[0-9a-f]{64}", artifact_sha256):
        raise ValueError("missing trusted artifact bytes/digest")
    digest = sha256(artifact_bytes)
    a = manifest["artifact"]
    if (type(a) is not dict or set(a) != {"name","bytes","sha256"}
            or type(a["bytes"]) is not int or a["name"] != "candidate.zip"
            or a["bytes"] != len(artifact_bytes) or a["sha256"] != digest
            or digest != artifact_sha256):
        raise ValueError("candidate artifact mismatch")
    return {"state": "candidate_bytes_verified", "aws_action_authorized": False,
            "artifact_sha256": digest, "git_commit": expected["git_commit"]}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("check-source", "build"))
    parser.add_argument("--dependencies", type=Path)
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if sys.version_info[:2] != (3,12):
        raise ValueError("Python 3.12 required")
    if args.command == "check-source":
        identity(os.environ)
        source_inventory(SOURCE)
        print("PASS source correlation (not release authorization)")
        return
    if args.dependencies is None or args.output is None:
        parser.error("build requires dependencies and output")
    manifest = build_candidate(SOURCE, args.dependencies, args.output, os.environ)
    print("PASS build candidate", manifest["artifact"]["sha256"])

if __name__ == "__main__":
    main()
