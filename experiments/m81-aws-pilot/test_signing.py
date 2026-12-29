import base64,unittest
from signing import sign,verify
class SignatureTests(unittest.TestCase):
    def test_exact_bytes_stable_id_new_timestamp(self):
        key="whsec_"+base64.b64encode(bytes(range(32))).decode()
        eid="84d22681-55db-4c11-a887-a669c1f27ac4"
        body=b'{"edition_id":"test","event_id":"84d22681-55db-4c11-a887-a669c1f27ac4"}'
        h=sign(body,eid,10000,key)
        # Independently computed with openssl dgst -sha256 -mac HMAC -macopt hexkey.
        self.assertEqual(h["webhook-signature"],"v1,jmtVdDit7vGw3QMNRveIncbMEfXLeUuK5a4fBB0igtI=")
        self.assertTrue(verify(body,h,key,10000))
        self.assertFalse(verify(body+b" ",h,key,10000));self.assertFalse(verify(body,h,key,10301))
        replay=sign(body,eid,10301,key)
        self.assertEqual(replay["webhook-id"],h["webhook-id"]);self.assertNotEqual(replay["webhook-signature"],h["webhook-signature"])
        self.assertTrue(verify(body,replay,key,10301))
        self.assertFalse(verify(body,{**replay,"webhook-id":"f7f0ff4f-5ae8-42fe-ac87-bcf60d93d492"},key,10301))
if __name__=="__main__":unittest.main(verbosity=2)
