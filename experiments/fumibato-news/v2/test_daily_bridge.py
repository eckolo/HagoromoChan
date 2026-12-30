import unittest
import post_core as p
import test_post_core as t
import daily_bridge as d
import test_run_post as r

DAY="2026-12-31"; DONE="2026-12-30T23:20:00Z"; REF="a"*40
def make(v=None,**kwargs):
    q={"day":DAY,"completed_at":DONE,"validator_ref":REF,"selected_item_ids":[t.ITEM],"receipt_health":"unknown",**kwargs}
    return d.ready_record(t.val() if v is None else v,**q)

class Daily(unittest.TestCase):
    def test_receipt_failure_does_not_block(self):
        for health in d.RECEIPT_HEALTH:
            rec=make(receipt_health=health)
            ans=d.daily_status(rec,day=DAY,now=t.NOW,source_observation="ready")
            self.assertEqual({"status":"ready","daily_should_wait":False,"include_news":True,"receipt_health":health},ans)
            self.assertEqual([t.ITEM],[i["item_id"] for i in rec["selected_items"]])
            self.assertEqual("existing_file_identity",rec["original_reference"]["kind"])
            self.assertNotIn("url",rec["original_reference"])
    def test_missing_does_not_wait(self):
        for status in ("missing","unverified","conflict","unknown","late"):
            self.assertEqual({"status":status,"daily_should_wait":False,"include_news":False},d.daily_status(None,day=DAY,now=t.NOW,source_observation=status))
    def test_late_and_wrong_issue(self):
        rec=make()
        self.assertEqual("wrong_issue",d.daily_status(rec,day="2027-01-01",now=p.utc("2027-01-01T00:00:00Z"),source_observation="ready")["status"])
        with self.assertRaises(p.IntakeError):make(completed_at="2026-12-30T23:31:00Z")
        with self.assertRaises(p.IntakeError):make(day="2027-01-01")
    def test_letter_never_daily(self):
        with self.assertRaises(p.IntakeError):make(t.val(t.fixture("letter")),selected_item_ids=[])
    def test_selection_and_body_integrity(self):
        rec=make(selected_item_ids=[])
        self.assertFalse(rec["selected_items"])
        for selected in ([t.ITEM,t.ITEM],[t.ITEM2]):
            with self.assertRaises(p.IntakeError):make(selected_item_ids=selected)
        v=t.val();v["body"]+="Changed"
        with self.assertRaises(p.IntakeError):make(v)
    def test_actual_cli_daily_ready(self):
        e=r.Entry()
        rc,out=e.cli("daily_ready",edition_date=DAY,completed_at=DONE,validator_ref=REF,selected_item_ids=[t.ITEM],receipt_health="failed")
        self.assertEqual(0,rc,out)
        rec=out["result"]
        rc,out=e.cli("daily_status",edition_date=DAY,ready_record=rec,source_observation="ready")
        self.assertEqual(0,rc,out)
        self.assertTrue(out["result"]["include_news"])
        self.assertFalse(out["result"]["daily_should_wait"])
        self.assertEqual("failed",out["result"]["receipt_health"])
