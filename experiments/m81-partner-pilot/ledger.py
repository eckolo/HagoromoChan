"""Single-use M81 synthetic partner ledger; no external dispatch in this module.

The request row is a permanent sentinel for the life of this dedicated pilot
table. Expiry is logical. Never TTL/delete the sentinel to make another slot.
An unknown dispatch is intentionally not a retryable state.
"""
from __future__ import annotations

import hashlib
import hmac
import json
import re
import time
import uuid

MAX_REQUEST_SECONDS = 1800
FEED = re.compile(r"[a-z0-9][a-z0-9-]{0,62}\Z", re.ASCII)
DIGEST = re.compile(r"[0-9a-f]{64}\Z", re.ASCII)
RECEIPT_NAMESPACE = uuid.UUID("121d4bf4-0313-4590-9c66-dbe20d011ea1")


class LedgerError(Exception):
    """Only stable codes escape the storage boundary, never backend details."""
    def __init__(self, code):
        self.code = code
        super().__init__(code)


def _require(test, code="invalid_input"):
    if not test:
        raise LedgerError(code)


def _valid_uuid(value):
    if type(value) is not str or len(value) != 36:
        return False
    try:
        return str(uuid.UUID(value)) == value and uuid.UUID(value).int != 0
    except (ValueError, AttributeError):
        return False


def _valid_digest(value):
    return type(value) is str and DIGEST.fullmatch(value) is not None


def _valid_epoch(value):
    return type(value) is int and 0 < value < (1 << 53)


def _sha(obj):
    return hashlib.sha256(json.dumps(obj, sort_keys=True, separators=(",", ":"),
                                    ensure_ascii=False).encode("utf-8")).hexdigest()


def request_digest(request_id, expires_at):
    _require(_valid_uuid(request_id) and _valid_epoch(expires_at))
    return _sha({"kind": "ping", "request_id": request_id, "expires_at": expires_at})


def result_digest(request_id, request_digest):
    _require(_valid_uuid(request_id) and _valid_digest(request_digest))
    return _sha({"kind": "pong", "request_id": request_id, "request_digest": request_digest})


_expected_result_digest = result_digest


def _s(value):
    return {"S": value}


def _n(value):
    return {"N": str(value)}


def _error_code(exc):
    # Works with botocore ClientError and injected offline fake clients.
    try:
        return exc.response["Error"]["Code"]
    except (AttributeError, KeyError, TypeError):
        return None


class Ledger:
    def __init__(self, client, table_name, feed_id, clock=time.time):
        _require(type(table_name) is str and bool(table_name))
        _require(type(feed_id) is str and FEED.fullmatch(feed_id) is not None)
        self.client = client
        self.table = table_name
        self.pk = f"partner#{feed_id}"
        self.clock = clock

    def _now(self):
        return int(self.clock())

    def _key(self, sk):
        return {"pk": _s(self.pk), "sk": _s(sk)}

    def _read(self, sk):
        try:
            response = self.client.get_item(TableName=self.table, Key=self._key(sk),
                                            ConsistentRead=True)
            item = response.get("Item")
            if item is None:
                return None
            _require(item["pk"] == _s(self.pk) and item["sk"] == _s(sk), "unavailable")
            row = {}
            for k, val in item.items():
                if type(val) is dict and set(val) == {"S"} and type(val["S"]) is str:
                    row[k] = val["S"]
                elif type(val) is dict and set(val) == {"N"} and type(val["N"]) is str:
                    row[k] = int(val["N"])
                else:
                    raise LedgerError("unavailable")
            return row
        except LedgerError:
            raise
        except Exception:
            raise LedgerError("unavailable") from None

    def _request(self, request_id):
        _require(_valid_uuid(request_id))
        row = self._read("request")
        if row is None or row.get("request_id") != request_id:
            raise LedgerError("not_found")
        _require(set(row) == {"pk", "sk", "kind", "request_id", "request_digest",
                              "expires_at", "dispatch_state"}, "unavailable")
        expiry = row["expires_at"]
        _require(row["kind"] == "ping" and _valid_epoch(expiry)
                 and _valid_digest(row["request_digest"])
                 and hmac.compare_digest(row["request_digest"], request_digest(request_id, expiry))
                 and row["dispatch_state"] in ("unknown", "accepted"), "unavailable")
        _require(expiry > self._now(), "expired")
        return self._request_public(row)

    @staticmethod
    def _request_public(row, claimed=False):
        return {k: row[k] for k in ("kind", "request_id", "request_digest",
                                    "expires_at", "dispatch_state")} | {"dispatch_claimed": claimed}

    def create(self, request_id, digest, expires_at):
        _require(_valid_uuid(request_id) and _valid_digest(digest) and _valid_epoch(expires_at))
        _require(hmac.compare_digest(digest, request_digest(request_id, expires_at)))
        now = self._now()
        _require(expires_at > now, "expired")
        _require(expires_at - now <= MAX_REQUEST_SECONDS)
        row = {"kind": "ping", "request_id": request_id, "request_digest": digest,
               "expires_at": expires_at, "dispatch_state": "unknown"}
        item = self._key("request") | {k: (_n(v) if type(v) is int else _s(v))
                                        for k, v in row.items()}
        try:
            # Durable unknown is the single winning claim. No write after a failed
            # or ambiguous call is ever permitted to claim the external dispatch.
            self.client.put_item(TableName=self.table, Item=item,
                                 ConditionExpression="attribute_not_exists(pk)")
        except Exception as exc:
            if _error_code(exc) != "ConditionalCheckFailedException":
                raise LedgerError("unavailable") from None
            existing = self._read("request")
            if existing is None:
                raise LedgerError("unavailable")
            _require(existing.get("request_id") == request_id
                     and existing.get("request_digest") == digest
                     and existing.get("expires_at") == expires_at, "conflict")
            return self._request(request_id)
        _require(expires_at > self._now(), "expired")
        return self._request_public(row, claimed=True)

    def status(self, request_id):
        return self._request(request_id)

    def get(self, request_id):
        return self._request(request_id)

    def record_dispatch(self, request_id, dispatch_state):
        _require(dispatch_state in ("unknown", "accepted"))
        row = self._request(request_id)
        if dispatch_state == "unknown" or row["dispatch_state"] == "accepted":
            return row
        try:
            self.client.update_item(
                TableName=self.table, Key=self._key("request"),
                UpdateExpression="SET dispatch_state = :accepted",
                ConditionExpression=("request_id = :rid AND request_digest = :digest "
                                     "AND expires_at > :now AND dispatch_state = :unknown"),
                ExpressionAttributeValues={":rid": _s(request_id),
                    ":digest": _s(row["request_digest"]), ":now": _n(self._now()),
                    ":accepted": _s("accepted"), ":unknown": _s("unknown")})
        except Exception as exc:
            if _error_code(exc) != "ConditionalCheckFailedException":
                raise LedgerError("unavailable") from None
            observed = self._request(request_id)
            _require(observed["dispatch_state"] == "accepted", "unavailable")
            return observed
        return self._request(request_id)

    def _receipt(self, req, digest):
        return {"kind": "pong", "request_id": req["request_id"],
                "request_digest": req["request_digest"], "result_digest": digest,
                "expires_at": req["expires_at"],
                "receipt_id": str(uuid.uuid5(RECEIPT_NAMESPACE,
                    f"{self.pk}:{req['request_id']}:{req['request_digest']}:{digest}"))}

    def _matching_receipt(self, req):
        expected = self._receipt(req, result_digest(req["request_id"], req["request_digest"]))
        for _ in range(2):
            result = self._read("result")
            outbox = self._read("outbox")
            if result is None and outbox is None:
                _require(req["expires_at"] > self._now(), "expired")
                return None
            if result is not None and outbox is not None:
                _require(result == ({"pk": self.pk, "sk": "result"} | expected)
                         and outbox == ({"pk": self.pk, "sk": "outbox"} | expected),
                         "unavailable")
                _require(req["expires_at"] > self._now(), "expired")
                return expected
            # Sequential reads can straddle a concurrent atomic commit; reread
            # once. A persistent partial state is never a valid receipt.
        raise LedgerError("unavailable")

    def result_get(self, request_id):
        return self._matching_receipt(self._request(request_id))

    def submit(self, request_id, request_digest, result_digest):
        _require(_valid_uuid(request_id) and _valid_digest(request_digest)
                 and _valid_digest(result_digest))
        req = self._request(request_id)
        _require(hmac.compare_digest(request_digest, req["request_digest"]), "conflict")
        _require(hmac.compare_digest(result_digest,
                  _expected_result_digest(request_id, request_digest)), "conflict")
        existing = self._matching_receipt(req)
        if existing is not None:
            return existing
        receipt = self._receipt(req, result_digest)
        now = self._now()
        _require(req["expires_at"] > now, "expired")
        rows = []
        for sk in ("result", "outbox"):
            item = self._key(sk) | {k: (_n(v) if type(v) is int else _s(v))
                                    for k, v in receipt.items()}
            rows.append({"Put": {"TableName": self.table, "Item": item,
                                 "ConditionExpression": "attribute_not_exists(pk)"}})
        check = {"ConditionCheck": {"TableName": self.table, "Key": self._key("request"),
            "ConditionExpression": ("request_id = :rid AND request_digest = :digest "
                                     "AND expires_at = :expiry AND expires_at > :now"),
            "ExpressionAttributeValues": {":rid": _s(request_id), ":digest": _s(request_digest),
                ":expiry": _n(req["expires_at"]), ":now": _n(now)}}}
        try:
            self.client.transact_write_items(TransactItems=[check] + rows)
        except Exception:
            # A concurrent winner or a lost transaction response can only be
            # acknowledged by strong readback of *both* matching committed rows.
            # Never automatically submit a second transaction here.
            observed = self._matching_receipt(self._request(request_id))
            if observed is not None:
                return observed
            raise LedgerError("unavailable") from None
        observed = self._matching_receipt(self._request(request_id))
        _require(observed is not None, "unavailable")
        return observed
