"""DynamoDB Local integration for the M81 partner ledger.

Set DDB_LOCAL_DIR to an independently checksum-verified DynamoDB Local >=3.x
distribution. The suite starts/stops one disposable local process and physical
DB directory, uses explicitly fake credentials, and never contacts AWS.
"""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
import unittest
import uuid

import boto3
from botocore.config import Config
from ledger import Ledger, LedgerError, request_digest, result_digest

RID = "cc184314-3772-4a55-90aa-b6153b5a3fd7"
OTHER = "ea7de42f-9bdf-4123-b247-6c8b4284f73d"
NOW = 1700000000
EXP = NOW + 600
FEED = "fixture"
PK = {"S": "partner#fixture"}


def client(port):
    return boto3.client("dynamodb", endpoint_url=f"http://127.0.0.1:{port}",
                        region_name="ap-northeast-1", aws_access_key_id="FAKEID",
                        aws_secret_access_key="FAKESECRET", aws_session_token="FAKETOKEN",
                        config=Config(proxies={}, connect_timeout=1, read_timeout=2,
                                      retries={"max_attempts": 0}))


class LostResponse:
    """Perform an actual local write, then discard exactly its first response."""
    def __init__(self, backend, operation):
        self.backend, self.operation, self.lost = backend, operation, False

    def __getattr__(self, name):
        actual = getattr(self.backend, name)
        if name != self.operation:
            return actual

        def hook(**kwargs):
            output = actual(**kwargs)
            if not self.lost:
                self.lost = True
                raise TimeoutError("fixture response discarded")
            return output
        return hook


class LedgerTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        directory = Path(os.environ["DDB_LOCAL_DIR"]).resolve(strict=True)
        if not (directory / "DynamoDBLocal.jar").is_file():
            raise RuntimeError("DDB_LOCAL_DIR lacks verified jar")
        cls.ddb_dir = directory
        cls.temp = tempfile.TemporaryDirectory(prefix="m81-ledger-ddb-")
        cls.addClassCleanup(cls.temp.cleanup)
        with socket.socket() as s:
            s.bind(("127.0.0.1", 0))
            cls.port = s.getsockname()[1]
        cls.process = None
        cls.addClassCleanup(cls.stop_server)
        cls.start_server()

    @classmethod
    def start_server(cls):
        cls.log = open(Path(cls.temp.name) / "local.log", "ab")
        cls.process = subprocess.Popen(
            ["java", f"-Djava.library.path={cls.ddb_dir / 'DynamoDBLocal_lib'}",
             "-jar", str(cls.ddb_dir / "DynamoDBLocal.jar"), "-port", str(cls.port),
             "-sharedDb", "-dbPath", cls.temp.name, "-disableTelemetry"],
            cwd=cls.temp.name, stdout=cls.log, stderr=subprocess.STDOUT)
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            if cls.process.poll() is not None:
                raise RuntimeError("DynamoDB Local exited")
            try:
                client(cls.port).list_tables()
                return
            except Exception:
                time.sleep(.2)
        raise RuntimeError("DynamoDB Local startup timeout")

    @classmethod
    def stop_server(cls):
        if cls.process is not None:
            cls.process.terminate()
            try:
                cls.process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                cls.process.kill()
                cls.process.wait(timeout=10)
            cls.process = None
            cls.log.close()

    def setUp(self):
        self.c = client(self.port)
        self.table = "m81-fixture-" + uuid.uuid4().hex
        self.c.create_table(TableName=self.table,
            AttributeDefinitions=[{"AttributeName": "pk", "AttributeType": "S"},
                                  {"AttributeName": "sk", "AttributeType": "S"}],
            KeySchema=[{"AttributeName": "pk", "KeyType": "HASH"},
                       {"AttributeName": "sk", "KeyType": "RANGE"}],
            BillingMode="PAY_PER_REQUEST")
        self.now = NOW
        self.l = self.ledger()
        self.digest = request_digest(RID, EXP)
        self.pong = result_digest(RID, self.digest)

    def ledger(self, backend=None, feed=FEED):
        return Ledger(backend or self.c, self.table, feed, lambda: self.now)

    def row(self, sk):
        return self.c.get_item(TableName=self.table,
            Key={"pk": PK, "sk": {"S": sk}}, ConsistentRead=True).get("Item")

    def raises(self, code, *args, **kwargs):
        with self.assertRaises(LedgerError) as err:
            args[0](*args[1:], **kwargs)
        self.assertEqual(err.exception.code, code)
        self.assertEqual(str(err.exception), code)

    def create(self):
        return self.l.create(RID, self.digest, EXP)

    def submit(self):
        return self.l.submit(RID, self.digest, self.pong)

    def test_01_fixed_digest(self):
        import hashlib
        expect = hashlib.sha256(('{"expires_at":1700000600,"kind":"ping","request_id":"'
                                 + RID + '"}').encode()).hexdigest()
        self.assertEqual(self.digest, expect)
        expect = hashlib.sha256(('{"kind":"pong","request_digest":"' + self.digest
                                 + '","request_id":"' + RID + '"}').encode()).hexdigest()
        self.assertEqual(self.pong, expect)

    def test_02_initial_absent(self):
        for op in (self.l.status, self.l.get, self.l.result_get):
            self.raises("not_found", op, RID)

    def test_03_create_once_and_ack(self):
        row = self.create()
        self.assertTrue(row["dispatch_claimed"])
        self.assertEqual(row["dispatch_state"], "unknown")
        self.assertEqual(self.row("request")["dispatch_state"], {"S": "unknown"})
        repeat = self.create()
        self.assertFalse(repeat["dispatch_claimed"])
        self.assertEqual(repeat, self.l.get(RID))
        self.assertIsNone(self.l.result_get(RID))
        accepted = self.l.record_dispatch(RID, "accepted")
        self.assertEqual(accepted["dispatch_state"], "accepted")
        self.assertEqual(self.l.record_dispatch(RID, "unknown"), accepted)
        self.assertEqual(self.create(), accepted)

    def test_04_conflicting_create(self):
        self.create()
        self.raises("conflict", self.l.create, OTHER, request_digest(OTHER, EXP), EXP)
        self.raises("conflict", self.l.create, RID, request_digest(RID, EXP+1), EXP+1)
        self.raises("not_found", self.l.status, OTHER)

    def test_05_malformed_and_maximum(self):
        for value in ("bad", RID.upper(), None, "00000000-0000-0000-0000-000000000000"):
            self.raises("invalid_input", self.l.create, value, self.digest, EXP)
        self.raises("invalid_input", self.l.create, RID, "f" * 64, EXP)
        self.raises("invalid_input", self.l.create, RID,
                    request_digest(RID, NOW+1801), NOW+1801)
        self.raises("invalid_input", self.l.create, RID, self.digest, True)
        self.raises("invalid_input", self.l.create, RID, self.digest, float(EXP))
        self.assertIsNone(self.row("request"))

    def test_06_expiry_is_logical_singleton(self):
        self.create()
        self.now = EXP
        for op in (self.l.status, self.l.get, self.l.result_get):
            self.raises("expired", op, RID)
        self.raises("expired", self.l.record_dispatch, RID, "accepted")
        self.raises("expired", self.submit)
        self.raises("expired", self.create)
        self.raises("conflict", self.l.create, OTHER, request_digest(OTHER, EXP+100), EXP+100)
        self.assertIsNotNone(self.row("request"))
        self.assertIsNone(self.row("result"))

    def test_07_result_atomic_and_idempotent(self):
        self.create()
        receipt = self.submit()
        self.assertEqual(receipt["kind"], "pong")
        self.assertEqual(receipt["request_digest"], self.digest)
        self.assertEqual(receipt["result_digest"], self.pong)
        self.assertEqual(receipt["expires_at"], EXP)
        self.assertEqual(receipt, self.submit())
        self.assertEqual(receipt, self.ledger(client(self.port)).result_get(RID))
        result = self.row("result")
        outbox = self.row("outbox")
        result.pop("sk")
        outbox.pop("sk")
        self.assertEqual(result, outbox)
        self.assertEqual(result["receipt_id"]["S"], receipt["receipt_id"])
        self.assertFalse(self.create()["dispatch_claimed"])

    def test_08_wrong_result(self):
        self.create()
        self.raises("conflict", self.l.submit, RID, "1" * 64, self.pong)
        self.raises("conflict", self.l.submit, RID, self.digest, "0" * 64)
        self.raises("invalid_input", self.l.submit, RID, self.digest, "fake")
        self.raises("not_found", self.l.submit, OTHER, self.digest, self.pong)
        self.assertIsNone(self.row("result"))
        self.assertIsNone(self.row("outbox"))

    def test_09_lost_create_response_never_reclaims(self):
        wrapped = LostResponse(self.c, "put_item")
        self.raises("unavailable", self.ledger(wrapped).create, RID, self.digest, EXP)
        self.assertTrue(wrapped.lost)
        self.assertEqual(self.row("request")["dispatch_state"]["S"], "unknown")
        self.assertFalse(self.create()["dispatch_claimed"])

    def test_10_lost_dispatch_ack_observes(self):
        self.create()
        wrapped = LostResponse(self.c, "update_item")
        self.raises("unavailable", self.ledger(wrapped).record_dispatch, RID, "accepted")
        self.assertEqual(self.l.status(RID)["dispatch_state"], "accepted")
        self.assertFalse(self.create()["dispatch_claimed"])

    def test_11_lost_result_response_recovers_exact(self):
        self.create()
        wrapped = LostResponse(self.c, "transact_write_items")
        receipt = self.ledger(wrapped).submit(RID, self.digest, self.pong)
        self.assertTrue(wrapped.lost)
        self.assertEqual(receipt, self.l.result_get(RID))
        self.assertEqual(receipt, self.submit())

    def test_12_partial_state_fails_closed(self):
        self.create()
        self.c.put_item(TableName=self.table,
            Item={"pk": PK, "sk": {"S": "outbox"}, "kind": {"S": "forged"}})
        self.raises("unavailable", self.submit)
        self.raises("unavailable", self.l.result_get, RID)
        self.assertIsNone(self.row("result"))

    def test_13_atomic_condition_failure_no_partial_result(self):
        self.create()
        original = self.c.transact_write_items
        table = self.table
        c = self.c

        class ConflictAtCommit:
            def __getattr__(self, name):
                return getattr(c, name)

            def transact_write_items(self, **kwargs):
                c.put_item(TableName=table,
                    Item={"pk": PK, "sk": {"S": "outbox"}, "kind": {"S": "forged"}})
                return original(**kwargs)

        self.raises("unavailable", self.ledger(ConflictAtCommit()).submit,
                    RID, self.digest, self.pong)
        self.assertIsNone(self.row("result"))

    def test_14_parallel_create_exactly_one_claim(self):
        def run(_):
            return self.ledger(client(self.port)).create(RID, self.digest, EXP)
        with ThreadPoolExecutor(max_workers=6) as pool:
            replies = list(pool.map(run, range(6)))
        self.assertEqual(sum(r["dispatch_claimed"] for r in replies), 1)

    def test_15_parallel_submit_exactly_one_receipt(self):
        self.create()
        def run(_):
            try:
                return self.ledger(client(self.port)).submit(RID, self.digest, self.pong)
            except LedgerError as exc:
                self.assertEqual(exc.code, "unavailable")
                return None
        with ThreadPoolExecutor(max_workers=6) as pool:
            replies = list(pool.map(run, range(6)))
        observed = self.l.result_get(RID)
        self.assertIsNotNone(observed)
        self.assertGreaterEqual(sum(r is not None for r in replies), 1)
        self.assertTrue(all(r is None or r == observed for r in replies))

    def test_16_restart_keeps_singleton_receipt(self):
        self.create()
        receipt = self.submit()
        self.stop_server()
        self.start_server()
        self.c = client(self.port)
        self.l = self.ledger()
        self.assertFalse(self.create()["dispatch_claimed"])
        self.assertEqual(self.l.result_get(RID), receipt)

    def test_17_feed_isolation(self):
        self.create()
        foreign = self.ledger(feed="other")
        self.raises("not_found", foreign.get, RID)
        self.raises("not_found", foreign.result_get, RID)
        self.assertTrue(foreign.create(OTHER, request_digest(OTHER, EXP), EXP)["dispatch_claimed"])
        self.assertFalse(self.create()["dispatch_claimed"])

    def test_18_malformed_persisted_state_not_returned(self):
        self.create()
        self.c.update_item(TableName=self.table, Key={"pk": PK, "sk":{"S":"request"}},
                           UpdateExpression="SET dispatch_state = :bad",
                           ExpressionAttributeValues={":bad":{"S":"arbitrary"}})
        self.raises("unavailable", self.l.status, RID)


if __name__ == "__main__":
    unittest.main(verbosity=2)
