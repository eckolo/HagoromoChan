"""One-shot, fail-closed synthetic webhook. No real POST in tests.
URL + bearer are loaded from a dedicated SSM SecureString after durable claim.
No automatic redirects, retries, exception text, response body or secret logging.
"""
from __future__ import annotations
import http.client
import json
import re
import ssl
import time
from urllib.parse import urlsplit
import uuid

APPROVED_HOST = "api2.cursor.sh"
SECRET_LIMIT = 4096
def _pairs(pairs):
    result={}
    for name,value in pairs:
        if name in result:
            raise ValueError("secret_invalid")
        result[name]=value
    return result

def _credentials(raw, expected_host):
    if expected_host != APPROVED_HOST or type(raw) is not str or len(raw)>SECRET_LIMIT:
        raise ValueError("secret_invalid")
    val=json.loads(raw,object_pairs_hook=_pairs)
    if type(val) is not dict or set(val)!={"url","authorization"}:
        raise ValueError("secret_invalid")
    url,auth=val["url"],val["authorization"]
    if (type(url) is not str or type(auth) is not str or
        not re.fullmatch(r"Bearer [A-Za-z0-9._~+/=-]{1,2048}",auth) or
        not 1<=len(url)<=2048 or any(not 33<=ord(c)<=126 for c in url)):
        raise ValueError("secret_invalid")
    p=urlsplit(url)
    if (p.scheme!="https" or p.netloc not in (expected_host,expected_host+":443") or
        p.hostname!=expected_host or p.username is not None or p.password is not None or
        p.port not in (None,443) or "#" in url or "\\" in url or not p.path.startswith("/") or
        p.path=="/" or p.path.startswith("//")):
        raise ValueError("secret_invalid")
    return p.path+("?" + p.query if p.query else ""),auth

def _connect(host,timeout):
    return http.client.HTTPSConnection(host,port=443,timeout=timeout, context=ssl.create_default_context())

class WebhookDispatcher:
    def __init__(self,load_secret,host,clock=time.time,connect=_connect):
        self.load_secret=load_secret
        self.host=host
        self.clock=clock
        self.connect=connect

    def invoke(self,request_id,expires_at,authorization_expiry):
        conn=None
        try:
            if (type(request_id) is not str or str(uuid.UUID(request_id))!=request_id or
                not uuid.UUID(request_id).int or type(expires_at) is not int or
                type(authorization_expiry) is not int):
                return "unknown"
            now=self.clock()
            deadline=min(expires_at,authorization_expiry)
            if not now<deadline or expires_at>now+1800:
                return "unknown"
            target,auth=_credentials(self.load_secret(),self.host)
            now=self.clock()
            if not now<deadline:
                return "unknown"
            payload=json.dumps({"schema_version":1,"kind":"partner_ping",
                                "request_id":request_id,"expires_at":expires_at},
                               separators=(",",":"),sort_keys=True).encode("ascii")
            # http.client has no redirects/automatic POST replay. Only one request call.
            conn=self.connect(self.host,min(5,deadline-now))
            if not self.clock()<deadline:
                return "unknown"
            conn.request("POST",target,body=payload,headers={
                "Authorization":auth,"Content-Type":"application/json","Accept":"application/json"})
            response=conn.getresponse()
            # A's verified acceptance was 200. No response content is needed/read.
            return "accepted" if response.status==200 else "unknown"
        except Exception:
            return "unknown"
        finally:
            if conn is not None:
                try:
                    conn.close()
                except Exception:
                    pass
