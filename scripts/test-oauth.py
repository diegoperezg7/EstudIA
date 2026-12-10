"""El flujo OAuth del conector de punta a punta, como lo hace ChatGPT, con la cuenta de prueba 1. Lo lanza
scripts/test-oauth.sh, que pasa URL, PUB, KEY (servicio), T1 (sesión normal de la cuenta 1, la que «inicia sesión»
en la página de consentimiento) y FIXTURE.

  1. Registra un cliente OAuth público de prueba (el registro dinámico sigue apagado).
  2. /oauth/authorize con PKCE manda a la página de consentimiento del Site URL.
  3. Lo que hace esa página, por API: ¿es miembro?, leer la solicitud, aprobarla.
  4. El código se cambia por un token con client_id; con él el conector lee, pero no se puede escribir.
  5. Borrar el cliente corta el acceso. Se borra siempre, también si algo falla."""
import base64, hashlib, json, os, secrets, sys, urllib.error, urllib.parse, urllib.request

URL, PUB, KEY, T1 = os.environ["URL"], os.environ["PUB"], os.environ["KEY"], os.environ["T1"]
MCP = f"{URL}/functions/v1/estudia-mcp"
REDIRECT = "http://localhost:4271/callback"  # no hace falta que escuche nadie: la vuelta se lee de la respuesta
problems = []


def expect(ok, what):
    print(("ok   " if ok else "MAL  ") + what)
    if not ok:
        problems.append(what)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        return None


def http(url, body=None, headers=None, method=None, form=False):
    h = {"apikey": PUB, **(headers or {})}
    data = None
    if body is not None:
        data = urllib.parse.urlencode(body).encode() if form else json.dumps(body).encode()
        h["Content-Type"] = "application/x-www-form-urlencoded" if form else "application/json"
    req = urllib.request.Request(url, data=data, headers=h, method=method or ("POST" if data is not None else "GET"))
    try:
        with urllib.request.build_opener(NoRedirect).open(req, timeout=60) as r:
            return r.status, dict(r.headers), r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read().decode()


def bearer(t, **extra):
    return {"Authorization": f"Bearer {t}", **extra}


ESTUDIA = {"Content-Profile": "estudia", "Accept-Profile": "estudia"}


def mcp(token, name, args):
    status, _, raw = http(MCP, {"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": args}},
                          bearer(token, Accept="application/json, text/event-stream"))
    if status != 200:
        return ""
    payload = raw if raw.strip().startswith("{") else "".join(l[5:] for l in raw.splitlines() if l.startswith("data:"))
    return json.loads(payload)["result"]["content"][0]["text"]


fixture = json.load(open(os.environ["FIXTURE"], encoding="utf-8"))
lid = fixture["id"].lower()
status, _, body = http(f"{URL}/rest/v1/rpc/push_lecture", {"payload": fixture}, bearer(T1, **ESTUDIA))
expect(status == 200, f"la cuenta 1 sube una clase de prueba ({status} {body[:40]})")

status, _, body = http(f"{URL}/auth/v1/admin/oauth/clients", {
    "client_name": "Cliente de prueba de EstudIA", "redirect_uris": [REDIRECT], "client_type": "public",
    "token_endpoint_auth_method": "none", "grant_types": ["authorization_code", "refresh_token"]}, bearer(KEY, apikey=KEY))
if status >= 300:
    sys.exit(f"registro del cliente: {status} {body[:300]}")
client_id = json.loads(body)["client_id"]
try:
    verifier = secrets.token_urlsafe(48)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
    state = secrets.token_urlsafe(16)
    q = urllib.parse.urlencode({"response_type": "code", "client_id": client_id, "redirect_uri": REDIRECT, "state": state,
                                "code_challenge": challenge, "code_challenge_method": "S256", "resource": MCP})
    status, headers, _ = http(f"{URL}/auth/v1/oauth/authorize?{q}")
    loc = {k.lower(): v for k, v in headers.items()}.get("location", "")
    expect(status in (302, 303) and "/oauth/consent?" in loc, f"authorize manda a la página de consentimiento ({status} {loc.split('?')[0]})")
    aid = urllib.parse.parse_qs(urllib.parse.urlparse(loc).query).get("authorization_id", [""])[0]

    status, _, body = http(f"{URL}/rest/v1/rpc/is_member", {}, bearer(T1, **ESTUDIA))
    expect(body.strip() == "true", "la página comprueba que la cuenta es de EstudIA")
    status, _, body = http(f"{URL}/auth/v1/oauth/authorizations/{aid}", None, bearer(T1))
    d = json.loads(body) if status == 200 else {}
    expect((d.get("client") or {}).get("name") == "Cliente de prueba de EstudIA" and d.get("redirect_uri") == REDIRECT,
           f"la página ve quién pide acceso y adónde vuelve ({status})")
    status, _, body = http(f"{URL}/auth/v1/oauth/authorizations/{aid}/consent", {"action": "approve"}, bearer(T1))
    back = json.loads(body).get("redirect_url", "") if status == 200 else ""
    cb = {k: v[0] for k, v in urllib.parse.parse_qs(urllib.parse.urlparse(back).query).items()}
    expect(back.startswith(REDIRECT) and cb.get("state") == state and "code" in cb, "aprobar devuelve al cliente con su state y un código")

    status, _, body = http(f"{URL}/auth/v1/oauth/token", {"grant_type": "authorization_code", "code": cb.get("code", ""),
                           "redirect_uri": REDIRECT, "client_id": client_id, "code_verifier": verifier}, form=True)
    tok = json.loads(body) if status == 200 else {}
    expect("access_token" in tok, f"el código se cambia por un token ({status})")
    token = tok.get("access_token", "x.e30.x")
    claims = json.loads(base64.urlsafe_b64decode(token.split(".")[1] + "==="))
    expect(claims.get("client_id") == client_id, "el token lleva el client_id del cliente")
    text = mcp(token, "listar_clases", {})
    expect(f"id: {lid}" in text, "con el token de OAuth el conector lista las clases")
    expect("0:31" in mcp(token, "buscar", {"texto": "objeto"}), "y busca")

    altered = dict(fixture, user_notes="escrito por ChatGPT", content_hash="huella-distinta", client_updated_at="2030-01-01T00:00:00Z")
    status, _, body = http(f"{URL}/rest/v1/rpc/push_lecture", {"payload": altered}, bearer(token, **ESTUDIA))
    expect(status == 403 and "42501" in body, f"con el token de OAuth no se puede cambiar una clase ({status})")
    status, _, body = http(f"{URL}/rest/v1/rpc/remove_lecture", {"lid": lid}, bearer(token, **ESTUDIA))
    expect(body.strip() == "false" or status >= 400, f"ni quitarla de la nube ({status} {body[:20]})")
    text = mcp(token, "leer_clase", {"id": lid})
    expect("Preguntar en tutoría" in text and "escrito por ChatGPT" not in text, "la clase sigue intacta")
finally:
    status, _, _ = http(f"{URL}/auth/v1/admin/oauth/clients/{client_id}", None, bearer(KEY, apikey=KEY), method="DELETE")
    expect(status < 300, f"cliente de prueba borrado ({status})")

status, _, _ = http(f"{URL}/auth/v1/oauth/token", {"grant_type": "refresh_token", "refresh_token": tok.get("refresh_token", ""),
                    "client_id": client_id}, form=True)
expect(status >= 400, f"con el cliente borrado ya no se renueva el acceso ({status})")

if problems:
    print(f"\nFALLAN {len(problems)}")
    sys.exit(1)
print("OAUTH OK")
