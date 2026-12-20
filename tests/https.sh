#!/bin/sh
# Verify web sessions through a TLS-terminating proxy with a locally trusted test certificate.
set -eu
. "$(dirname "$0")/lib.sh"
image=${1:-pacanido:0.4.4}
work=$(mktemp -d)
network=$(docker network create "pacanido-https-$(basename "$work")")
proxy=
server=
cleanup() {
    if [ -n "$server" ]; then docker rm -f "$server" >/dev/null; fi
    if [ -n "$proxy" ]; then docker rm -f "$proxy" >/dev/null; fi
    docker network rm "$network" >/dev/null
    rm -rf "$work"
}
trap cleanup EXIT
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=127.0.0.1 -addext subjectAltName=IP:127.0.0.1 \
    -keyout "$work/key.pem" -out "$work/cert.pem" >/dev/null 2>&1
cat > "$work/nginx.conf" <<'CONFIG'
events {}
http {
  access_log off;
  resolver 127.0.0.11 valid=1s;
  server {
    listen 8443 ssl;
    ssl_certificate /pilot/cert.pem;
    ssl_certificate_key /pilot/key.pem;
    location / {
      set $backend pacanido:8080;
      proxy_pass http://$backend;
      proxy_set_header Host $http_host;
    }
  }
}
CONFIG
proxy=$(docker run -d --network "$network" -p 127.0.0.1::8443 -v "$work:/pilot:ro" nginx:stable-alpine nginx -c /pilot/nginx.conf -g 'daemon off;')
PACANIDO_BASE_URL=https://$(docker port "$proxy" 8443/tcp)
PACANIDO_TEST_PASSWORD=$(python3 -c 'import secrets;print(secrets.token_urlsafe(32))')
export PACANIDO_BASE_URL PACANIDO_TEST_PASSWORD
server=$(docker run -d --network "$network" --network-alias pacanido -e PACANIDO_BASE_URL "$image")
wait_ready "$server" "$PACANIDO_BASE_URL/api/discovery" --cacert "$work/cert.pem"
printf '%s\n' "$PACANIDO_TEST_PASSWORD" | docker exec -i "$server" dotnet Pacanido.dll create-admin operator
SSL_CERT_FILE=$work/cert.pem python3 - <<'PY'
import http.cookiejar,json,os,ssl
from urllib.request import Request,build_opener,HTTPCookieProcessor,HTTPSHandler
from urllib.error import HTTPError
base=os.environ['PACANIDO_BASE_URL']
jar=http.cookiejar.CookieJar()
context=ssl.create_default_context(cafile=os.environ['SSL_CERT_FILE'])
session=build_opener(HTTPCookieProcessor(jar),HTTPSHandler(context=context))
login=Request(base+'/admin/login',headers={'Content-Type':'application/json','X-Pacanido-Request':'admin'},
    data=json.dumps({'username':'operator','password':os.environ['PACANIDO_TEST_PASSWORD']}).encode())
with session.open(login) as response:
    cookie=response.headers['Set-Cookie'].lower()
    assert all(s in cookie for s in ('secure','httponly','samesite=strict'))
with session.open(base+'/admin/status') as response:
    assert json.load(response)['baseUrl']==base
try:session.open(Request(base+'/admin/logout',data=b''))
except HTTPError as e:assert e.code==403
else:raise AssertionError('Missing CSRF header accepted')
with session.open(Request(base+'/admin/logout',data=b'',headers={'X-Pacanido-Request':'admin'})) as response:assert response.status==204
print('HTTPS reverse-proxy sign-in, Secure/HttpOnly/SameSite cookie, CSRF enforcement and logout passed.')
PY
