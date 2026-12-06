"""Check pairing, individual revocation and offline account recovery."""
from urllib.error import HTTPError

def check(base,api,admin):
    password="A distinct pilot test passphrase 34"
    login={"username":"pairing-viewer","password":password}
    user=api(base,"/admin/users","POST",login,admin)["id"]
    token=api(base,"/api/login","POST",login)["token"]
    def phone_code():
        return api(base,"/api/device/phone-code","POST",{},token)["deviceCode"]
    def redeem(code):
        return api(base,"/api/device/token","POST",{"deviceCode":code})
    old_code, current_code = phone_code(), phone_code()
    mobile = redeem(current_code)
    assert mobile["username"] == login["username"] and mobile["access_token"] != token
    api(base,"/api/media/libraries",token=mobile["access_token"])
    for invalid in [old_code, current_code]:
        try:redeem(invalid)
        except HTTPError as error:assert error.code == 400
        else:raise AssertionError("Replaced or redeemed phone code accepted")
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
    print("Device pairing, individual session revocation and local recovery passed.")
