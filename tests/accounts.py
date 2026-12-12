"""Check pairing, individual revocation and offline account recovery."""
from urllib.error import HTTPError

def check_admin_phone_code(base, login):
    """The console issues codes with its cookie, which requires the CSRF header."""
    import json
    from http.cookiejar import CookieJar
    from urllib.request import HTTPCookieProcessor, Request, build_opener
    opener = build_opener(HTTPCookieProcessor(CookieJar()))
    def call(path, method, csrf=True, body=None):
        headers = {"Content-Type": "application/json"}
        if csrf: headers["X-Pacanido-Request"] = "admin"
        data = json.dumps(body).encode() if body is not None else None
        with opener.open(Request(base + path, data=data, headers=headers, method=method), timeout=15) as response:
            raw = response.read()
            return json.loads(raw) if raw else None
    call("/admin/login", "POST", body=login)
    try: call("/admin/device/phone-code", "POST", csrf=False)
    except HTTPError as error: assert error.code == 403
    else: raise AssertionError("Phone code issued without the CSRF header")
    assert call("/admin/device/account", "GET")["username"] == login["username"]
    pair = call("/api/device/authorize", "POST", body={"name": "Kitchen TV"})
    digits = pair["user_code"]
    assert len(digits) == 6 and digits.isascii() and digits.isdigit()
    assert pair["verification_uri_complete"] == pair["verification_uri"] + "#code=" + digits
    code = {"userCode": digits[:3] + " " + digits[3:]}
    review = call("/admin/device/inspect", "POST", body=code)
    assert review["deviceName"] == "Kitchen TV" and review["username"] == login["username"]
    approval = {**code, "reviewId": review["reviewId"]}
    try: call("/admin/device/confirm", "POST", csrf=False, body=approval)
    except HTTPError as error: assert error.code == 403
    else: raise AssertionError("Device confirmed without the CSRF header")
    call("/admin/login", "POST", body=login)
    try: call("/admin/device/confirm", "POST", body=approval)
    except HTTPError as error: assert error.code == 400
    else: raise AssertionError("Review accepted after the session changed")
    approval["reviewId"] = call("/admin/device/inspect", "POST", body=code)["reviewId"]
    call("/admin/device/confirm", "POST", body=approval)
    paired = api_redeem(base, pair["device_code"])
    assert paired["username"] == login["username"]
    issued = call("/admin/device/phone-code", "POST")
    assert issued["expiresIn"] == 120 and len(issued["deviceCode"]) == 64
    call("/admin/device/phone-code", "DELETE")
    try: api_redeem(base, issued["deviceCode"])
    except HTTPError as error: assert error.code == 400
    else: raise AssertionError("Revoked console phone code accepted")

def api_redeem(base, code):
    from provider import api
    return api(base,"/api/device/token","POST",{"deviceCode":code})

def check(base,api,admin):
    password="A distinct pilot test passphrase 34"
    login={"username":"pairing-viewer","password":password}
    user=api(base,"/admin/users","POST",login,admin)["id"]
    token=api(base,"/api/login","POST",{**login,"deviceName":"Test laptop"})["token"]
    def phone_code():
        return api(base,"/api/device/phone-code","POST",{},token)["deviceCode"]
    def redeem(code):
        return api(base,"/api/device/token","POST",{"deviceCode":code})
    old_code, current_code = phone_code(), phone_code()
    mobile = redeem(current_code)
    assert mobile["username"] == login["username"] and mobile["access_token"] != token
    api(base,"/api/media/libraries",token=mobile["access_token"])
    # Hiding a code on screen revokes it on the server.
    hidden_code = phone_code()
    api(base,"/api/device/phone-code","DELETE",token=token)
    for invalid in [old_code, current_code, hidden_code]:
        try:redeem(invalid)
        except HTTPError as error:assert error.code == 400
        else:raise AssertionError("Replaced, redeemed or revoked phone code accepted")
    # A standard OAuth client can redeem a phone code with the form grant and its own client_id.
    from urllib.parse import urlencode
    from urllib.request import Request as FormRequest, urlopen as form_open
    import json as form_json
    form = urlencode({"grant_type": "urn:ietf:params:oauth:grant-type:device_code", "client_id": "phone-app", "device_code": phone_code()}).encode()
    with form_open(FormRequest(base + "/api/device/token", data=form, headers={"Content-Type": "application/x-www-form-urlencoded"}, method="POST"), timeout=15) as response:
        assert form_json.loads(response.read())["username"] == login["username"]
    devices = api(base,"/api/media/sessions",token=token)
    assert [d["device"] for d in devices].count("Phone paired from Test laptop") == 2, devices
    check_admin_phone_code(base, login)
    # Malformed device requests are client errors, not server errors.
    from urllib.request import Request, urlopen
    for path, body, headers, status in [
        ("/api/device/authorize", None, {}, 415),
        ("/api/device/token", b"device_code=x", {"Content-Type": "text/plain"}, 415),
        ("/api/device/confirm", b"{}", {"Content-Type": "application/json", "Authorization": "Bearer " + token}, 400),
        ("/api/device/inspect", b"{}", {"Content-Type": "application/json", "Authorization": "Bearer " + token}, 400),
    ]:
        try: urlopen(Request(base + path, data=body, headers=headers, method="POST"), timeout=15)
        except HTTPError as error: assert error.code == status, (path, error.code)
        else: raise AssertionError(path + " accepted a malformed request")
    pair=api(base,"/api/device/authorize","POST",{"name":"Test TV"})
    code={"userCode":pair["user_code"]}
    assert api(base,"/api/device/inspect","POST",code,token)["deviceName"]=="Test TV"
    api(base,"/api/device/confirm","POST",code,token)
    tv=api(base,"/api/device/token","POST",{"deviceCode":pair["device_code"]})["access_token"]
    devices=api(base,"/api/media/sessions",token=token)
    target=next(item for item in devices if item["device"]=="Test TV")
    api(base,"/api/media/sessions/"+target["id"],"DELETE",token=token)
    try:api(base,"/api/media/libraries",token=tv)
    except HTTPError as error:assert error.code==401
    else:raise AssertionError("Revoked TV session accepted")
    import os
    recovery=api(base,"/admin/users/"+user+"/recovery","POST",{"password":os.environ["PACANIDO_TEST_PASSWORD"]},admin)
    login["password"]="Another unique offline recovery phrase 61"
    api(base,"/api/recover","POST",{"password":login["password"],"code":recovery["code"]})
    assert api(base,"/api/login","POST",login)["token"]
    try:api(base,"/api/media/libraries",token=token)
    except HTTPError as error:assert error.code==401
    else:raise AssertionError("Pre-recovery session accepted")
    # Wrong administrator passwords on the recovery endpoint are throttled.
    statuses=[]
    for attempt in range(4):
        try:api(base,"/admin/users/"+user+"/recovery","POST",{"password":"Not the admin passphrase "+str(attempt)},admin)
        except HTTPError as error:statuses.append(error.code)
        else:raise AssertionError("Wrong password created a recovery code")
    assert statuses[0]==403 and 429 in statuses, statuses
    print("Device pairing, individual session revocation and local recovery passed.")
