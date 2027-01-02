import base64
import copy
import hashlib
import io
import json
import unittest
import zipfile
from dataclasses import replace

import native_ci as ci
import native_registrar as r

ACCOUNT = "123456789012"
NAME = "assistant-bridge-ci-0123456789"
SHA = "a" * 40
EXE = "12345678-1111-2222-3333-123456789abc"
SRC_ACTION = "12345678-1111-2222-3333-123456789abd"
BLD_ACTION = "12345678-1111-2222-3333-123456789abe"
BLD_ID = NAME + "-build:12345678-1111-2222-3333-123456789abf"
BUCKET = f"{NAME}-{ACCOUNT}-{r.REGION}"
RELEASE = "assistant-bridge-test-release-012345"
SOURCE_KEY = NAME + "/SourceArti/source"
CANDIDATE_KEY = NAME + "/CandidateA/output"
ZIP_BYTES = b"reviewed deterministic zip fixture"

def archive(rows):
    b = io.BytesIO()
    with zipfile.ZipFile(b, "w", zipfile.ZIP_DEFLATED) as z:
        for k, v in rows:
            z.writestr(k, v)
    return b.getvalue()


class Pipeline:
    def get_pipeline_execution(self, **kwargs):
        assert kwargs == {"pipelineName": NAME, "pipelineExecutionId": EXE}
        return copy.deepcopy(self.execution)
    def list_action_executions(self, **kwargs):
        assert kwargs["pipelineName"] == NAME and kwargs["filter"] == {"pipelineExecutionId": EXE}
        if self.paged:
            return {"actionExecutionDetails": copy.deepcopy(self.actions[:1]), "nextToken": "more"} if "nextToken" not in kwargs else {"actionExecutionDetails": copy.deepcopy(self.actions[1:])}
        return {"actionExecutionDetails": copy.deepcopy(self.actions)}
    def batch_get_builds(self, **kwargs):
        assert kwargs == {"ids": [BLD_ID]}
        return {"builds": [copy.deepcopy(self.build)]}
    def __init__(self):
        self.paged = False
        self.execution = {"pipelineExecution": {"pipelineName": NAME, "pipelineExecutionId": EXE,
            "pipelineVersion": 3, "status": "Succeeded", "executionMode": "QUEUED",
            "variables": [{"name": "ExpectedCommit", "resolvedValue": SHA}],
            "artifactRevisions": [{"name": "SourceArtifact", "revisionId": SHA}]}}
        def art(name, key):
            return {"name": name, "s3location": {"bucket": BUCKET, "key": key}}
        def action(stage, name, aid, cat, provider, config, inp, out, extra):
            return {"stageName": stage, "actionName": name, "actionExecutionId": aid,
                "pipelineExecutionId": EXE, "pipelineVersion": 3, "status": "Succeeded",
                "input": {"region": r.REGION, "actionTypeId": {"category": cat, "provider": provider, "owner": "AWS", "version": "1"},
                    "resolvedConfiguration": config, "inputArtifacts": inp},
                "output": {"outputArtifacts": out, **extra}}
        src = art("SourceArtifact", SOURCE_KEY)
        dst = art("CandidateArtifact", CANDIDATE_KEY)
        self.actions = [
            action("Source", "Source", SRC_ACTION, "Source", "CodeStarSourceConnection",
                {"FullRepositoryId": ci.REPOSITORY, "OutputArtifactFormat": "CODE_ZIP", "DetectChanges": "false"}, [], [src],
                {"outputVariables": {"CommitId": SHA, "FullRepositoryName": ci.REPOSITORY}}),
            action("BuildOnly", "BuildCandidate", BLD_ACTION, "Build", "CodeBuild",
                {"ProjectName": NAME + "-build"}, [src], [dst],
                {"executionResult": {"externalExecutionId": BLD_ID}})]
        self.build = {"id": BLD_ID, "arn": f"arn:aws:codebuild:{r.REGION}:{ACCOUNT}:build/{BLD_ID}",
            "projectName": NAME + "-build", "buildStatus": "SUCCEEDED", "buildComplete": True,
            "initiator": "codepipeline/" + NAME, "resolvedSourceVersion": SHA, "source": {"type": "CODEPIPELINE"},
            "artifacts": {"location": f"arn:aws:s3:::{BUCKET}/{CANDIDATE_KEY}"},
            "environment": {"environmentVariables": [{"name": k, "value": v, "type": "PLAINTEXT"} for k,v in {
                "M81_SOURCE_REPOSITORY": ci.REPOSITORY, "M81_EXPECTED_COMMIT": SHA,
                "M81_SOURCE_COMMIT": SHA, "M81_PIPELINE_EXECUTION_ID": EXE}.items()]}}


class S3:
    def __init__(self, source, candidate):
        self.objects = {(BUCKET, SOURCE_KEY): [("sv", source)], (BUCKET, CANDIDATE_KEY): [("cv", candidate)]}
        self.puts = []
        self.gets = []
        self.versioning = "Enabled"
        self.uncertain = False
        self.bad_readback = False
        self.invalid_return = False
    def get_bucket_versioning(self, **kw):
        self.owner(kw)
        return {"Status": self.versioning}
    def owner(self, kw):
        assert kw["ExpectedBucketOwner"] == ACCOUNT
    def list_object_versions(self, **kw):
        self.owner(kw)
        items = self.objects.get((kw["Bucket"], kw["Prefix"]), [])
        return {"IsTruncated": False, "Versions": [{"Key": kw["Prefix"], "VersionId": ver, "IsLatest": i == len(items)-1}
                    for i, (ver, _) in enumerate(items)]}
    def get_object(self, **kw):
        self.owner(kw)
        self.gets.append(kw)
        ver = kw["VersionId"]
        content = dict(self.objects[(kw["Bucket"], kw["Key"])])[ver]
        if self.bad_readback and kw["Bucket"] == RELEASE:
            content += b"!"
        return {"VersionId": ver, "ContentLength": len(content), "Body": io.BytesIO(content)}
    def put_object(self, **kw):
        self.owner(kw)
        self.puts.append(kw)
        assert kw["IfNoneMatch"] == "*"
        assert kw["ChecksumSHA256"] == base64.b64encode(hashlib.sha256(kw["Body"]).digest()).decode()
        key = (kw["Bucket"], kw["Key"])
        assert key not in self.objects
        self.objects[key] = [("rv", kw["Body"])]
        if self.uncertain:
            raise TimeoutError("unknown after write")
        return {"VersionId": "null" if self.invalid_return else "rv", "ChecksumSHA256": kw["ChecksumSHA256"]}


class RegistrarTests(unittest.TestCase):
    def setUp(self):
        self.files = {k: k.encode() for k in ci.FILES}
        hashes = {k: ci.sha256(v) for k,v in self.files.items()}
        self.review = r.Review(ACCOUNT, NAME, 3, EXE, SHA, hashes, ci.sha256(ZIP_BYTES), RELEASE, "sv", "cv")
        self.manifest = {"schema_version": 1, **self.review.identity, "state": "build_candidate_only",
            "aws_action_authorized": False, "artifact": {"name": "candidate.zip", "bytes": len(ZIP_BYTES),
            "sha256": ci.sha256(ZIP_BYTES)}, "source_sha256": hashes, "python_version": "3.12.16",
            "reproducible_two_builds": True}
        self.cp = Pipeline()
        self.s3 = S3(self.source_zip(), self.candidate_zip())
    def source_zip(self):
        return archive([(r.SOURCE_PREFIX+k,v) for k,v in self.files.items()])
    def candidate_zip(self, payload=ZIP_BYTES):
        return archive([("candidate.json", json.dumps(self.manifest)), ("candidate.zip", payload)])
    def register(self):
        return r.register_once(self.cp, self.cp, self.s3, self.review, approved_review_hash=self.review.review_hash)
    def reject(self):
        with self.assertRaises(ValueError):
            self.register()
        self.assertEqual(self.s3.puts, [])
    def test_success_exact_registration(self):
        self.cp.paged = True
        result = self.register()
        self.assertEqual(result["state"], "registered_artifact_only")
        self.assertEqual(result["zip_version"], "rv")
        self.assertEqual(result["zip_sha256"], ci.sha256(ZIP_BYTES))
        self.assertFalse(result["deployment_authorized"])
        self.assertEqual(len(self.s3.puts), 1)
        self.assertEqual(self.s3.puts[0]["Bucket"], RELEASE)
        self.assertEqual({q["VersionId"] for q in self.s3.gets}, {"sv","cv","rv"})
    def test_unapproved_review(self):
        with self.assertRaises(ValueError):
            r.register_once(self.cp, self.cp, self.s3, self.review, approved_review_hash="0"*64)
        self.assertFalse(self.s3.puts)
    def test_pipeline_revision(self):
        self.cp.execution["pipelineExecution"]["artifactRevisions"][0]["revisionId"] = "b"*40
        self.reject()
    def test_pipeline_unsuccessful(self):
        self.cp.execution["pipelineExecution"]["status"] = "InProgress"
        self.reject()
    def test_pipeline_variable_mismatch(self):
        self.cp.execution["pipelineExecution"]["variables"][0]["resolvedValue"] = "b"*40
        self.reject()
    def test_wrong_build_revision(self):
        self.cp.build["resolvedSourceVersion"] = "b"*40
        self.reject()
    def test_wrong_build_arn(self):
        self.cp.build["arn"] = self.cp.build["arn"].replace(ACCOUNT, "9"*12)
        self.reject()
    def test_failed_build(self):
        self.cp.build["buildStatus"] = "FAILED"
        self.reject()
    def test_wrong_build_environment(self):
        self.cp.build["environment"]["environmentVariables"][0]["value"] = "other/repo"
        self.reject()
    def test_retried_action_rejected(self):
        self.cp.actions.append(copy.deepcopy(self.cp.actions[-1]))
        self.reject()
    def test_other_bucket_rejected(self):
        self.cp.actions[-1]["output"]["outputArtifacts"][0]["s3location"]["bucket"] = RELEASE
        self.reject()
    def test_unmatched_codebuild_output(self):
        self.cp.build["artifacts"]["location"] += "x"
        self.reject()
    def test_source_byte_mismatch(self):
        self.files["receiver.py"] = b"altered"
        self.s3.objects[(BUCKET, SOURCE_KEY)] = [("sv", self.source_zip())]
        self.reject()
    def test_self_asserted_digest_not_enough(self):
        payload = b"malicious new payload"
        self.manifest["artifact"].update(bytes=len(payload), sha256=ci.sha256(payload))
        self.s3.objects[(BUCKET, CANDIDATE_KEY)] = [("cv", self.candidate_zip(payload))]
        self.reject()
    def test_duplicate_manifest_keys(self):
        raw = json.dumps(self.manifest).replace('"schema_version": 1', '"schema_version": 2, "schema_version": 1')
        self.s3.objects[(BUCKET,CANDIDATE_KEY)] = [("cv", archive([("candidate.json",raw),("candidate.zip",ZIP_BYTES)]))]
        self.reject()
    def test_source_traversal(self):
        self.s3.objects[(BUCKET,SOURCE_KEY)] = [("sv",archive([("../escape", b"bad")]))]
        self.reject()
    def test_candidate_extra_member(self):
        raw = archive([("candidate.json",json.dumps(self.manifest)),("candidate.zip",ZIP_BYTES),("evil",b"bad")])
        self.s3.objects[(BUCKET,CANDIDATE_KEY)] = [("cv",raw)]
        self.reject()
    def test_source_version_changed(self):
        self.s3.objects[(BUCKET,SOURCE_KEY)] = [("other",self.source_zip())]
        self.reject()
    def test_multiple_versions_even_same_bytes(self):
        self.s3.objects[(BUCKET,CANDIDATE_KEY)].append(("new",self.candidate_zip()))
        self.reject()
    def test_suspended_versioning(self):
        self.s3.versioning = "Suspended"
        self.reject()
    def test_delete_marker_not_absent(self):
        original = self.s3.list_object_versions
        def list_versions(**kw):
            if kw["Bucket"] == RELEASE:
                return {"IsTruncated": False, "DeleteMarkers": [{"Key": kw["Prefix"], "VersionId": "deleted", "IsLatest": True}]}
            return original(**kw)
        self.s3.list_object_versions = list_versions
        self.reject()
    def test_version_pagination_checks_later_conflict(self):
        original = self.s3.list_object_versions
        def list_versions(**kw):
            if kw["Bucket"] == RELEASE:
                if "KeyMarker" not in kw:
                    return {"IsTruncated": True, "NextKeyMarker": kw["Prefix"], "NextVersionIdMarker": "older"}
                return {"IsTruncated": False, "Versions": [{"Key": kw["Prefix"], "VersionId": "older", "IsLatest": True}]}
            return original(**kw)
        self.s3.list_object_versions = list_versions
        self.reject()
    def test_action_changes_between_readbacks(self):
        orig = self.cp.get_pipeline_execution
        count = 0
        def execution(**kw):
            nonlocal count
            count += 1
            result = orig(**kw)
            if count > 1:
                result["pipelineExecution"]["status"] = "Stopped"
            return result
        self.cp.get_pipeline_execution = execution
        self.reject()
    def test_review_hash_cannot_be_mutated(self):
        old = self.review.review_hash
        self.manifest["source_sha256"]["receiver.py"] = "b"*64
        self.assertEqual(self.review.review_hash, old)
        with self.assertRaises(TypeError):
            self.review.source_sha256["receiver.py"] = "b"*64
    def test_release_key_existing(self):
        key = "assistant-bridge/" + self.review.artifact_sha256 + ".zip"
        self.s3.objects[(RELEASE,key)] = [("existing",ZIP_BYTES)]
        self.reject()
    def test_unknown_write_no_retry(self):
        self.s3.uncertain = True
        with self.assertRaises(TimeoutError):
            self.register()
        self.assertEqual(len(self.s3.puts), 1)
        with self.assertRaisesRegex(ValueError, "release_key_already_has_history"):
            self.register()
        self.assertEqual(len(self.s3.puts), 1)
    def test_wrong_version_readback_no_retry(self):
        self.s3.invalid_return = True
        with self.assertRaisesRegex(ValueError, "registration_result_unknown"):
            self.register()
        self.assertEqual(len(self.s3.puts), 1)
    def test_wrong_bytes_readback_no_retry(self):
        self.s3.bad_readback = True
        with self.assertRaisesRegex(ValueError, "release_version_readback_mismatch"):
            self.register()
        self.assertEqual(len(self.s3.puts), 1)

if __name__ == "__main__":
    unittest.main()
