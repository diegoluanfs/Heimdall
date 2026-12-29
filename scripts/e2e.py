"""Synthetic HTTPS protocol smoke test; no credentials/tokens are printed."""
import base64
import hashlib
import hmac
import re
import struct
import time
import json
import os
import secrets
import ssl
import urllib.error
import urllib.parse
import urllib.request
from email import policy
from email.parser import BytesParser
from html.parser import HTMLParser
from http.cookiejar import CookieJar
from pathlib import Path

BASE = "https://localhost:7443"
REDIRECT = "com.lumis.colorrush:/oauth2redirect"

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None

class Fields(HTMLParser):
    def __init__(self):
        super().__init__()
        self.values = {}
    def handle_starttag(self, tag, attrs):
        a = dict(attrs)
        if tag == "input" and a.get("type") == "hidden" and "name" in a:
            self.values[a["name"]] = a.get("value", "")

def hidden(body):
    p = Fields()
    p.feed(body.decode())
    return p.values

def browser():
    return urllib.request.build_opener(
        urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=os.environ["TEST_CA"])),
        urllib.request.HTTPCookieProcessor(CookieJar()), NoRedirect())

def call(opener, path, data=None, headers=None):
    url = path if path.startswith(BASE + "/") else BASE + path
    req = urllib.request.Request(url, data=urllib.parse.urlencode(data).encode() if data is not None else None, headers=headers or {})
    try:
        with opener.open(req, timeout=15) as r:
            return r.status, r.headers, r.read()
    except urllib.error.HTTPError as e:
        return e.code, e.headers, e.read()

def check(condition, message):
    if not condition:
        raise AssertionError(message)
    print("PASS:", message)

def submit(opener, path, form_path, values):
    status, _, body = call(opener, form_path)
    assert status == 200, f"form {form_path}: {status}"
    return call(opener, path, {**hidden(body), **values})

def b64(value):
    return base64.urlsafe_b64encode(value).decode().rstrip("=")

b = browser()
s, _, body = call(b, "/.well-known/openid-configuration")
check(s == 200, "OIDC discovery")
d = json.loads(body)
check(d["issuer"] == BASE + "/", "canonical HTTPS issuer")
check(d["code_challenge_methods_supported"] == ["S256"], "discovery advertises only PKCE S256")
check("password" not in d["grant_types_supported"] and "implicit" not in d["grant_types_supported"], "legacy grants disabled")
s, _, body = call(b, d["jwks_uri"])
check(s == 200 and bool(json.loads(body)["keys"]), "public JWKS")
check(call(b, "/health/ready")[0] == 200, "PostgreSQL and migrated schema ready")
name = f"player-{secrets.token_hex(5)}@example.invalid"
password = secrets.token_urlsafe(28)
registration = {"name": "Jogador de teste", "email": name, "password": password, "confirmPassword": password, "acceptNotice": "true"}
s, _, login_body = call(b, "/account/login")
check(s == 200 and b"/account/register" in login_body and b"/brand/heimdall.webp" in login_body, "registration link and brand visible")
s, h, logo = call(b, "/brand/heimdall.webp")
check(s == 200 and h.get("Content-Type", "").startswith("image/webp") and logo.startswith(b"RIFF"), "original logo served as WebP")
check(call(b, "/account/notice")[0] == 200, "staging privacy notice")
check(call(b, "/account/register", registration)[0] == 400, "registration without CSRF rejected")
s, _, result = submit(b, "/account/register", "/account/register", {**registration, "confirmPassword": "different-password"})
check(s == 200 and b"role=\"alert\"" in result, "mismatched password rejected")
check(not list(Path(os.environ["Email__PickupDirectory"]).glob("*.eml")), "invalid registration sends no email")
s, _, result = submit(b, "/account/register", "/account/register", {**registration, "acceptNotice": "false"})
check(s == 200 and b"role=\"alert\"" in result, "notice acceptance mandatory")
check(submit(b, "/account/register", "/account/register", registration)[0] == 200, "registration")
check(submit(b, "/account/login", "/account/login", {"email": name, "password": password})[0] == 200, "unconfirmed user cannot login")
mail = sorted(Path(os.environ["Email__PickupDirectory"]).glob("*.eml"))
check(bool(mail), "verification email delivered to isolated pickup")
message = BytesParser(policy=policy.default).parsebytes(mail[-1].read_bytes())
url = message.get_body(preferencelist=("plain",)).get_content().strip()
s, _, body = call(b, url)
check(s == 200, "verification link")
check(call(b, "/account/confirm", hidden(body))[0] == 200, "email confirmation")
s, _, _ = submit(b, "/account/login", "/account/login", {"email": name, "password": password})
check(s == 302, "confirmed user login")
check(submit(browser(), "/account/register", "/account/register", registration)[0] == 200, "duplicate gets generic response")
check(len(list(Path(os.environ["Email__PickupDirectory"]).glob("*.eml"))) == 1, "duplicate registration sends no new email")
check(b"Jogador de teste" in call(b, "/account/security")[2], "profile name persisted")
s, h, _ = submit(b, "/account/profile", "/account/security", {"name": "Jogador revisado", "password": "invalid-password"})
check(s == 403 or (s == 302 and "/account/denied" in h.get("Location", "")), "profile requires reauthentication")
check(b"Jogador de teste" in call(b, "/account/security")[2], "failed profile update does not modify name")
s, h, _ = submit(b, "/account/profile", "/account/security", {"name": "Jogador revisado", "password": password})
check(s == 302 and "/account/security" in h.get("Location", ""), "profile update succeeds")
check(b"Jogador revisado" in call(b, "/account/security")[2], "profile update persisted")
check(call(b, "/admin")[0] in (302, 403), "player denied administrator console")
check(call(b, "/account/logout", {})[0] == 400, "CSRF rejects unsafe logout")
verifier = secrets.token_urlsafe(48)
challenge = b64(hashlib.sha256(verifier.encode()).digest())
params = {"client_id": "colorrush-dev", "redirect_uri": REDIRECT, "response_type": "code",
          "scope": "openid offline_access lumiscore.profile.read", "state": "synthetic-state",
          "nonce": "synthetic-nonce", "code_challenge": challenge, "code_challenge_method": "S256"}
path = "/connect/authorize?" + urllib.parse.urlencode(params)
s, h, body = call(b, path)
check(s == 200, "interactive consent")
s, h, _ = call(b, "/connect/authorize", {**hidden(body), "decision": "allow"})
check(s in (302, 303) and h.get("Location", "").startswith(REDIRECT), "authorization code redirect")
values = urllib.parse.parse_qs(urllib.parse.urlparse(h["Location"]).query)
check(values.get("state") == ["synthetic-state"] and "code" in values, "state preserved")
grant = {"grant_type": "authorization_code", "client_id": "colorrush-dev", "redirect_uri": REDIRECT, "code": values["code"][0],
         "code_verifier": verifier}
s, _, body = call(b, "/connect/token", grant)
check(s == 200, "code + PKCE S256 exchanged")
tokens = json.loads(body)
check("refresh_token" in tokens and "id_token" in tokens, "OIDC issues refresh and ID token")
def jwt_payload(token):
    middle = token.split(".")[1]
    return json.loads(base64.urlsafe_b64decode(middle + "=" * (-len(middle) % 4)))
access = jwt_payload(tokens["access_token"])
check(access["aud"] == "lumiscore" or access["aud"] == ["lumiscore"], "audience restricted to LumisCore")
check("heimdall_stamp" not in access, "internal security stamp not disclosed")
check(jwt_payload(tokens["id_token"])["nonce"] == "synthetic-nonce", "OIDC ID token nonce preserved")
check(call(b, "/connect/userinfo", headers={"Authorization":"Bearer " + tokens["access_token"]})[0] == 200, "userinfo validates access token")
check(call(b, "/connect/userinfo", headers={"Authorization":"Bearer " + tokens["id_token"]})[0] in (400, 401, 403), "ID token rejected as access token")
parts = tokens["access_token"].split(".")
parts[2] = ("A" if parts[2][0] != "A" else "B") + parts[2][1:]
check(call(b, "/connect/userinfo", headers={"Authorization":"Bearer " + ".".join(parts)})[0] in (400, 401, 403), "tampered signature rejected")
check(call(b, "/connect/token", grant)[0] in (400, 401), "authorization code single use")
refresh = {"grant_type":"refresh_token","client_id":"colorrush-dev","refresh_token":tokens["refresh_token"]}
s, _, body = call(b, "/connect/token", refresh)
# A code replay may revoke the whole authorization; create a new authorized grant for refresh testing if necessary.
if s != 200:
    s, _, body = call(b, path)
    assert s == 200
    s, h, _ = call(b, "/connect/authorize", {**hidden(body), "decision":"allow"})
    grant["code"] = urllib.parse.parse_qs(urllib.parse.urlparse(h["Location"]).query)["code"][0]
    s, _, body = call(b, "/connect/token", grant)
    assert s == 200
    tokens = json.loads(body)
    refresh["refresh_token"] = tokens["refresh_token"]
    s, _, body = call(b, "/connect/token", refresh)
check(s == 200, "refresh rotation")
rotated = json.loads(body)
check(rotated["refresh_token"] != refresh["refresh_token"], "fresh refresh token")
check(call(b, "/connect/token", refresh)[0] in (400, 401), "refresh replay rejected")
check(call(b, "/connect/token", {**refresh,"refresh_token":rotated["refresh_token"]})[0] in (400, 401), "refresh reuse revokes the active family")
# Revoke endpoint is idempotent for an already revoked token.
check(call(b, "/connect/revoke", {"client_id":"colorrush-dev","token":rotated["refresh_token"]})[0] == 200, "revocation endpoint")
check(call(b, "/connect/token", {**refresh,"refresh_token":rotated["refresh_token"]})[0] in (400, 401), "revoked refresh token rejected")
bad = dict(params, redirect_uri="https://example.invalid/steal")
check(call(b, "/connect/authorize?" + urllib.parse.urlencode(bad))[0] == 400, "unregistered redirect rejected")
bad = dict(params, code_challenge_method="plain")
status, h, _ = call(b, "/connect/authorize?" + urllib.parse.urlencode(bad))
check(status == 400 or "error=" in h.get("Location", ""), "plain PKCE rejected")
machine = {"grant_type":"client_credentials","client_id":"lumiscore-dev", "client_secret":os.environ["Bootstrap__LumisCoreSecret"], "scope":"lumiscore.service.read"}
s, _, body = call(b, "/connect/token", machine)
check(s == 200, "service credentials")
machine_claims = jwt_payload(json.loads(body)["access_token"])
check(machine_claims["sub"] == "service:lumiscore-dev", "service identity distinct from user")
check(call(b, "/connect/token", {**machine,"scope":"lumiscore.profile.read"})[0] in (400, 401, 403), "service cannot impersonate player scope")
# Recovery email and password reset
recovery_browser = browser()
check(submit(recovery_browser, "/account/recover", "/account/recover", {"email": name})[0] == 200, "password recovery request")
mail = sorted(Path(os.environ["Email__PickupDirectory"]).glob("*.eml"), key=lambda p: p.stat().st_mtime_ns)
message = BytesParser(policy=policy.default).parsebytes(mail[-1].read_bytes())
reset_url = message.get_body(preferencelist=("plain",)).get_content().strip()
s, _, body = call(recovery_browser, reset_url)
assert s == 200, f"reset form: {s}"
new_password = secrets.token_urlsafe(28)
check(call(recovery_browser, "/account/reset", {**hidden(body), "password":new_password})[0] == 200, "password recovery executes")
check(submit(recovery_browser, "/account/login", "/account/login", {"email": name, "password": new_password})[0] == 302, "new password works")
# Synthetic admin must enroll TOTP before accessing administration.
admin = browser()
admin_credentials = {"email":os.environ["Bootstrap__AdminEmail"],"password":os.environ["Bootstrap__AdminPassword"]}
check(submit(admin, "/account/login", "/account/login", admin_credentials)[0] == 302, "admin password accepted")
check(call(admin, "/admin")[0] in (302,403), "admin without MFA denied")
s, _, body = submit(admin, "/account/setup-mfa", "/account/security", {"password":admin_credentials["password"]})
check(s == 200, "authenticator enrollment requires password")
key = re.search(r"<code>([A-Z2-7]+)</code>",body.decode()).group(1)
raw = base64.b32decode(key + "=" * (-len(key) % 8))
def totp():
    digest = hmac.new(raw, struct.pack(">Q",int(time.time())//30),hashlib.sha1).digest()
    offset = digest[-1] & 0x0f
    return str((struct.unpack(">I",digest[offset:offset+4])[0] & 0x7fffffff)%1000000).zfill(6)
s, _, body = call(admin, "/account/enable-mfa", {**hidden(body), "password":admin_credentials["password"], "code":totp()})
check(s == 200 and "Guarde seus códigos" in body.decode(), f"TOTP enabled and recovery codes generated (HTTP {s})")
s, h, _ = submit(admin, "/account/login", "/account/login", admin_credentials)
check(s == 302 and "/account/mfa" in h.get("Location",""), "admin login requires second factor")
s, _, _ = submit(admin, "/account/mfa", "/account/mfa", {"code":totp()})
check(s == 302, "TOTP verifies")
check(call(admin,"/admin")[0] == 200, "MFA admin console authorized")
check(call(admin,"/api/v1/admin/users")[0] == 200, "MFA admin API authorized")
check(submit(recovery_browser, "/account/privacy-request", "/account/security", {"password": new_password})[0] == 200, "privacy deletion request registered")
s, _, body = call(admin, "/api/v1/admin/audit")
check(s == 200 and any(item["operation"] == "privacy.deletion_requested" for item in json.loads(body)), "privacy request visible to MFA admin")
print("Protocol smoke complete.")
