"""Trusted AWS-native CI artifact registrar adapter, offline candidate.

No clients, credentials, CLI, deployment or IAM are provisioned here. The
caller must construct independently reviewed inputs, and supply narrowly
scoped AWS clients with retries disabled for the conditional write.
"""
from __future__ import annotations
import base64
import hashlib
import io
import json
import re
import stat
import zipfile
from dataclasses import dataclass
from types import MappingProxyType
import native_ci as ci

REGION = "ap-northeast-1"
SOURCE_PREFIX = "experiments/m81-partner-pilot/"
MAX_OUTER = 64 * 1024 * 1024
MAX_SOURCE = 256 * 1024 * 1024
MAX_MANIFEST = 64 * 1024
MAX_SOURCE_MEMBER = 8 * 1024 * 1024
MAX_SOURCE_ENTRIES = 20000
MAX_PAGES = 20


def need(ok, why):
    if not ok:
        raise ValueError(why)


def matches(value, pattern):
    return type(value) is str and re.fullmatch(pattern, value) is not None


def digest(value):
    return matches(value, r"[0-9a-f]{64}") and value != "0" * 64


def opaque_version(value):
    return matches(value, r"(?!null$)[A-Za-z0-9_+./=-]{1,256}")


def one(items, why):
    need(type(items) is list and len(items) == 1, why)
    return items[0]


def uuid_id(value):
    return matches(value, r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}") and value != "00000000-0000-0000-0000-000000000000"


@dataclass(frozen=True)
class Review:
    # Trusted context: this is not parsed from source zip, candidate.json,
    # Git metadata supplied by the build, or an event payload.
    account: str
    pipeline: str
    pipeline_version: int
    execution_id: str
    git_commit: str
    source_sha256: dict
    artifact_sha256: str
    release_bucket: str
    source_version: str
    candidate_version: str

    def __post_init__(self):
        need(matches(self.account, r"[0-9]{12}"), "account")
        need(matches(self.pipeline, r"assistant-bridge-ci-[0-9a-f]{10}"), "pipeline")
        need(type(self.pipeline_version) is int and self.pipeline_version > 0, "pipeline_version")
        need(uuid_id(self.execution_id), "execution_id")
        need(matches(self.git_commit, r"[0-9a-f]{40}") and self.git_commit != "0" * 40, "git_commit")
        need(type(self.source_sha256) is dict and set(self.source_sha256) == set(ci.FILES)
             and all(digest(v) for v in self.source_sha256.values()), "trusted_source_inventory")
        object.__setattr__(self, "source_sha256", MappingProxyType(dict(self.source_sha256)))
        need(digest(self.artifact_sha256), "trusted_independent_artifact_digest")
        need(matches(self.release_bucket, r"assistant-bridge-[a-z0-9-]{8,45}") and len(self.release_bucket) <= 63
             and self.release_bucket != self.ci_bucket and not self.release_bucket.startswith("assistant-bridge-ci-"), "release_bucket")
        need(opaque_version(self.source_version) and opaque_version(self.candidate_version), "trusted_version_pin")

    @property
    def ci_bucket(self):
        return f"{self.pipeline}-{self.account}-{REGION}"

    @property
    def project(self):
        return self.pipeline + "-build"

    @property
    def identity(self):
        return {"repository": ci.REPOSITORY, "git_commit": self.git_commit,
                "pipeline_execution_id": self.execution_id}

    @property
    def review_hash(self):
        d = {**vars(self), "source_sha256": dict(self.source_sha256)}
        return ci.sha256(json.dumps(d, sort_keys=True, separators=(",", ":")).encode())


def artifact_location(rows, expected_name, review):
    row = one(rows, "artifact_cardinality")
    need(row.get("name") == expected_name, "artifact_name")
    location = row.get("s3location", {})
    key = location.get("key")
    need(location.get("bucket") == review.ci_bucket and
         matches(key, re.escape(review.pipeline) + r"/[A-Za-z0-9_./=-]{1,500}") and
         all(p not in ("", ".", "..") for p in key.split("/")), "artifact_location")
    return key


def provider_observation(cp, cb, review):
    # Only official response fields, not normalized status booleans from build.
    e = cp.get_pipeline_execution(pipelineName=review.pipeline,
        pipelineExecutionId=review.execution_id)["pipelineExecution"]
    need(e.get("pipelineName") == review.pipeline and e.get("pipelineExecutionId") == review.execution_id
         and e.get("pipelineVersion") == review.pipeline_version and e.get("status") == "Succeeded"
         and e.get("executionMode") == "QUEUED", "pipeline_execution")
    v = one(e.get("variables"), "pipeline_variables")
    need(v.get("name") == "ExpectedCommit" and v.get("resolvedValue") == review.git_commit, "pipeline_expected_revision")
    rev = one(e.get("artifactRevisions"), "source_revision")
    need(rev.get("name") == "SourceArtifact" and rev.get("revisionId") == review.git_commit, "source_revision")
    rows, token, seen = [], None, set()
    for _ in range(MAX_PAGES):
        args = {"pipelineName": review.pipeline, "filter": {"pipelineExecutionId": review.execution_id}}
        if token:
            args["nextToken"] = token
        page = cp.list_action_executions(**args)
        need(type(page.get("actionExecutionDetails")) is list, "action_page")
        rows.extend(page["actionExecutionDetails"])
        token = page.get("nextToken")
        if not token:
            break
        need(type(token) is str and token not in seen, "action_page_cycle")
        seen.add(token)
    else:
        raise ValueError("action_pages_incomplete")
    need(len(rows) == 2, "unexpected_or_retried_action")
    by_name = {}
    for r in rows:
        name = (r.get("stageName"), r.get("actionName"))
        need(name not in by_name and r.get("pipelineExecutionId") == review.execution_id
             and r.get("pipelineVersion") == review.pipeline_version and r.get("status") == "Succeeded"
             and uuid_id(r.get("actionExecutionId")), "action_identity")
        by_name[name] = r
    need(set(by_name) == {("Source", "Source"), ("BuildOnly", "BuildCandidate")}, "action_names")
    source, build = by_name[("Source", "Source")], by_name[("BuildOnly", "BuildCandidate")]
    need(source["actionExecutionId"] != build["actionExecutionId"], "action_identity")
    si, so = source["input"], source["output"]
    bi, bo = build["input"], build["output"]
    for inp, category, provider in ((si, "Source", "CodeStarSourceConnection"), (bi, "Build", "CodeBuild")):
        t = inp.get("actionTypeId", {})
        need(t.get("category") == category and t.get("provider") == provider and
             t.get("owner") == "AWS" and t.get("version") == "1" and inp.get("region") == REGION, "action_type")
    need(si.get("resolvedConfiguration", {}).get("FullRepositoryId") == ci.REPOSITORY
         and si["resolvedConfiguration"].get("OutputArtifactFormat") == "CODE_ZIP"
         and si["resolvedConfiguration"].get("DetectChanges") == "false", "source_configuration")
    vars = so.get("outputVariables", {})
    need(vars.get("CommitId") == review.git_commit and vars.get("FullRepositoryName") == ci.REPOSITORY, "source_output_revision")
    source_key = artifact_location(so.get("outputArtifacts"), "SourceArtifact", review)
    need(artifact_location(bi.get("inputArtifacts"), "SourceArtifact", review) == source_key, "build_source_path")
    need(bi.get("resolvedConfiguration", {}).get("ProjectName") == review.project, "build_project")
    candidate_key = artifact_location(bo.get("outputArtifacts"), "CandidateArtifact", review)
    need(candidate_key != source_key, "artifact_alias")
    build_id = bo.get("executionResult", {}).get("externalExecutionId")
    need(type(build_id) is str and build_id.startswith(review.project + ":") and
         uuid_id(build_id.removeprefix(review.project + ":")), "build_execution_id")
    q = cb.batch_get_builds(ids=[build_id])
    need(not q.get("buildsNotFound"), "build_not_found")
    b = one(q.get("builds"), "build_cardinality")
    need(b.get("id") == build_id and b.get("arn") == f"arn:aws:codebuild:{REGION}:{review.account}:build/{build_id}"
         and b.get("projectName") == review.project and b.get("buildStatus") == "SUCCEEDED"
         and b.get("buildComplete") is True and b.get("initiator") == "codepipeline/" + review.pipeline
         and b.get("resolvedSourceVersion") == review.git_commit
         and b.get("source", {}).get("type") == "CODEPIPELINE", "build_identity_or_status")
    need(b.get("artifacts", {}).get("location") == f"arn:aws:s3:::{review.ci_bucket}/{candidate_key}", "codebuild_output_path")
    env = b.get("environment", {}).get("environmentVariables", [])
    expected = {"M81_SOURCE_REPOSITORY": ci.REPOSITORY, "M81_EXPECTED_COMMIT": review.git_commit,
                "M81_SOURCE_COMMIT": review.git_commit, "M81_PIPELINE_EXECUTION_ID": review.execution_id}
    for name, value in expected.items():
        row = one([x for x in env if x.get("name") == name], "build_environment_cardinality")
        need(row.get("value") == value and row.get("type") == "PLAINTEXT", "build_environment")
    return {"source_action_id": source["actionExecutionId"], "build_action_id": build["actionExecutionId"],
            "build_id": build_id, "source_key": source_key, "candidate_key": candidate_key}


def versioning(s3, bucket, owner):
    need(s3.get_bucket_versioning(Bucket=bucket, ExpectedBucketOwner=owner).get("Status") == "Enabled",
         "bucket_versioning_not_enabled")


def versions(s3, bucket, key, owner):
    found, marker, seen = [], {}, set()
    for _ in range(MAX_PAGES):
        p = s3.list_object_versions(Bucket=bucket, Prefix=key, ExpectedBucketOwner=owner, **marker)
        for group in ("Versions", "DeleteMarkers"):
            for item in p.get(group, []):
                if item.get("Key") == key:
                    found.append((group, item))
        if p.get("IsTruncated") is False:
            return found
        need(p.get("IsTruncated") is True, "version_listing_unknown")
        a, b = p.get("NextKeyMarker"), p.get("NextVersionIdMarker")
        need(type(a) is str and type(b) is str and (a,b) not in seen, "version_page_cycle")
        seen.add((a,b))
        marker = {"KeyMarker": a, "VersionIdMarker": b}
    raise ValueError("version_pages_incomplete")


def exact_single_version(s3, bucket, key, owner, version):
    group, row = one(versions(s3, bucket, key, owner), "version_not_unique")
    need(group == "Versions" and row.get("VersionId") == version and row.get("IsLatest") is True,
         "version_not_exact_current")


def read_version(s3, bucket, key, owner, version, limit):
    need(opaque_version(version), "version_pin")
    res = s3.get_object(Bucket=bucket, Key=key, VersionId=version, ExpectedBucketOwner=owner)
    body = res["Body"]
    try:
        length = res.get("ContentLength")
        need(res.get("VersionId") == version and type(length) is int and 0 < length <= limit, "object_version_or_size")
        # StreamingBody.read(n) may return less; require exact declared length.
        chunks, left = [], length
        while left:
            chunk = body.read(min(left, 1024 * 1024))
            need(type(chunk) is bytes and 0 < len(chunk) <= left, "object_truncated")
            chunks.append(chunk)
            left -= len(chunk)
        need(body.read(1) == b"", "object_extra_bytes")
        return b"".join(chunks)
    finally:
        body.close()


def archive_index(z, maximum, total):
    infos = z.infolist()
    need(0 < len(infos) <= maximum, "archive_entry_count")
    names = {}
    size = 0
    for info in infos:
        name = info.orig_filename
        path = name[:-1] if name.endswith("/") else name
        mode = (info.external_attr >> 16) & 0xFFFF
        need(name == info.filename and path and not name.startswith("/") and
             "\\" not in name and ":" not in name and not any(ord(c) < 32 or ord(c) == 127 for c in name) and
             all(p not in ("", ".", "..") for p in path.split("/")) and
             path not in names and stat.S_IFMT(mode) in (0, stat.S_IFREG, stat.S_IFDIR) and
             (stat.S_IFMT(mode) != stat.S_IFDIR or info.is_dir()) and
             not (info.flag_bits & 1) and info.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED),
             "unsafe_or_duplicate_archive_member")
        names[path] = info
        size += info.file_size
        need(size <= total, "archive_expanded_size")
    return names


def json_unique(raw):
    def unique(pairs):
        result = {}
        for k, v in pairs:
            need(k not in result, "duplicate_manifest_key")
            result[k] = v
        return result
    return json.loads(raw.decode("utf-8"), object_pairs_hook=unique,
                      parse_constant=lambda _: (_ for _ in ()).throw(ValueError("nonfinite_manifest")))


def inspect_artifacts(source_raw, candidate_raw, review):
    # Read entries in memory only; do not extract into filesystem or execute source.
    with zipfile.ZipFile(io.BytesIO(source_raw)) as z:
        rows = archive_index(z, MAX_SOURCE_ENTRIES, MAX_SOURCE * 2)
        for name, expected in review.source_sha256.items():
            info = rows.get(SOURCE_PREFIX + name)
            need(info is not None and not info.is_dir() and info.file_size <= MAX_SOURCE_MEMBER, "missing_reviewed_source")
            need(ci.sha256(z.read(info)) == expected, "source_zip_git_digest_mismatch")
    with zipfile.ZipFile(io.BytesIO(candidate_raw)) as z:
        rows = archive_index(z, 2, MAX_OUTER)
        need(set(rows) == {"candidate.json", "candidate.zip"} and all(not i.is_dir() for i in rows.values()), "candidate_archive_shape")
        need(rows["candidate.json"].file_size <= MAX_MANIFEST, "manifest_size")
        manifest = json_unique(z.read(rows["candidate.json"]))
        payload = z.read(rows["candidate.zip"])
    ci.verify_candidate(manifest, payload, review.identity, dict(review.source_sha256), review.artifact_sha256)
    # The reviewed digest is independently rebuilt; not a digest calculated
    # solely from the very untrusted candidate manifest.
    return payload


def verify(cp, cb, s3, review):
    observed = provider_observation(cp, cb, review)
    versioning(s3, review.ci_bucket, review.account)
    values = {}
    for name, version, limit in (("source", review.source_version, MAX_SOURCE),
                                  ("candidate", review.candidate_version, MAX_OUTER)):
        key = observed[name + "_key"]
        exact_single_version(s3, review.ci_bucket, key, review.account, version)
        values[name] = read_version(s3, review.ci_bucket, key, review.account, version, limit)
        exact_single_version(s3, review.ci_bucket, key, review.account, version)
    result = inspect_artifacts(values["source"], values["candidate"], review)
    need(provider_observation(cp, cb, review) == observed, "execution_changed_during_verification")
    for name, version in (("source", review.source_version), ("candidate", review.candidate_version)):
        exact_single_version(s3, review.ci_bucket, observed[name + "_key"], review.account, version)
    return result, {**observed, "review_hash": review.review_hash, "git_commit": review.git_commit,
        "source_version": review.source_version, "candidate_version": review.candidate_version,
        "source_zip_sha256": ci.sha256(values["source"]), "candidate_outer_sha256": ci.sha256(values["candidate"]),
        "artifact_sha256": ci.sha256(result), "deployment_authorized": False}


def register_once(cp, cb, s3, review, *, approved_review_hash):
    """One conditional version registration, NOT deployment approval.

    approved_review_hash must come through a separately authorized registrar
    invocation. It is not an IAM or user-authentication mechanism. Do not call
    until real service permissions, expiry, costs and scope have been reviewed.
    On any put/readback uncertainty, STOP. Observe exact existing version using
    a separate read-only reconciliation; never retry the write automatically.
    """
    need(approved_review_hash == review.review_hash, "registration_scope_not_approved")
    payload, evidence = verify(cp, cb, s3, review)
    bucket, owner = review.release_bucket, review.account
    key = "assistant-bridge/" + review.artifact_sha256 + ".zip"
    versioning(s3, bucket, owner)
    need(not versions(s3, bucket, key, owner), "release_key_already_has_history")
    # Explicit create-only write, with digest checked by the service. The
    # version history precheck is not sufficient without server conditional.
    checksum = base64.b64encode(hashlib.sha256(payload).digest()).decode("ascii")
    put = s3.put_object(Bucket=bucket, Key=key, Body=payload, ExpectedBucketOwner=owner,
        IfNoneMatch="*", ChecksumSHA256=checksum, ContentType="application/zip")
    ver = put.get("VersionId")
    need(opaque_version(ver) and put.get("ChecksumSHA256") == checksum, "registration_result_unknown")
    exact_single_version(s3, bucket, key, owner, ver)
    stored = read_version(s3, bucket, key, owner, ver, MAX_OUTER)
    need(stored == payload, "release_version_readback_mismatch")
    exact_single_version(s3, bucket, key, owner, ver)
    return {**evidence, "state": "registered_artifact_only", "release_bucket": bucket,
            "release_key": key, "zip_sha256": review.artifact_sha256, "zip_version": ver,
            "requires_template_and_separate_release_review": True}
