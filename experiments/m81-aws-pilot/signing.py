"""Standard Webhooks signature primitive for local fixture only; no I/O."""
import base64,hashlib,hmac,re,uuid
def _key(secret):
    if type(secret)is not str or not secret.startswith("whsec_"):raise ValueError("Invalid secret")
    key=base64.b64decode(secret[6:],validate=True)
    if not 24<=len(key)<=64:raise ValueError("Invalid secret length")
    return key
def sign(body,event_id,epoch_seconds,secret):
    if type(body)is not bytes or not 0<len(body)<=4096:raise ValueError("Invalid event bytes")
    if str(uuid.UUID(event_id))!=event_id:raise ValueError("Invalid ID")
    if type(epoch_seconds)is not int or epoch_seconds<1:raise ValueError("Invalid timestamp")
    payload=event_id.encode("ascii")+b"."+str(epoch_seconds).encode("ascii")+b"."+body
    signature=base64.b64encode(hmac.new(_key(secret),payload,hashlib.sha256).digest()).decode()
    return {"webhook-id":event_id,"webhook-timestamp":str(epoch_seconds),"webhook-signature":"v1,"+signature}
def verify(body,received,secret,now):
    try:
        epoch=received["webhook-timestamp"]
        if not re.fullmatch(r"[1-9][0-9]{0,12}",epoch) or abs(now-int(epoch))>300:return False
        expected=sign(body,received["webhook-id"],int(epoch),secret)["webhook-signature"]
        return any(hmac.compare_digest(expected,candidate) for candidate in received["webhook-signature"].split())
    except (ValueError,TypeError,AttributeError,KeyError,OverflowError):return False
