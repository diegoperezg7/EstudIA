"""Llamadas MCP de verdad a estudia-mcp con dos cuentas de prueba. Lo lanza scripts/test-conector.sh."""
import json
import os
import sys
import urllib.error
import urllib.request

URL, PUB, T1, T2 = os.environ["URL"], os.environ["PUB"], os.environ["T1"], os.environ["T2"]
MCP = f"{URL}/functions/v1/estudia-mcp"
problems = []


def expect(ok, what):
    print(("ok   " if ok else "MAL  ") + what)
    if not ok:
        problems.append(what)


def http(url, body=None, token=None, headers=None, method=None):
    h = {"Content-Type": "application/json", "apikey": PUB, **(headers or {})}
    if token:
        h["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, data=None if body is None else json.dumps(body).encode(), headers=h,
                                 method=method or ("POST" if body is not None else "GET"))
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, dict(r.headers), r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read().decode()


def mcp(token, method, params):
    status, _, raw = http(MCP, {"jsonrpc": "2.0", "id": 1, "method": method, "params": params}, token,
                          {"Accept": "application/json, text/event-stream"})
    if status != 200:
        raise RuntimeError(f"{method}: HTTP {status}")
    payload = raw if raw.strip().startswith("{") else "".join(l[5:] for l in raw.splitlines() if l.startswith("data:"))
    return json.loads(payload)


def call(token, name, args):
    r = mcp(token, "tools/call", {"name": name, "arguments": args})["result"]
    return r["content"][0]["text"], r.get("isError", False)


# Una clase inventada para la cuenta 1, subida como lo hace la app.
fixture = json.load(open("shared/fixtures/cloud-lecture-1.input.json", encoding="utf-8"))
lid = fixture["id"].lower()
status, _, body = http(f"{URL}/rest/v1/rpc/push_lecture", {"payload": fixture}, T1,
                       {"Content-Profile": "estudia", "Accept-Profile": "estudia"})
expect(status == 200 and json.loads(body) in ("stored", "unchanged"), f"la cuenta 1 sube una clase de prueba ({status} {body[:80]})")

# Sin token: 401 y la pista para el login OAuth.
status, headers, _ = http(MCP, {"jsonrpc": "2.0", "id": 1, "method": "tools/list"})
www = {k.lower(): v for k, v in headers.items()}.get("www-authenticate", "")
expect(status == 401 and "resource_metadata" in www, f"sin sesión responde 401 con la ruta del login OAuth ({status})")
status, _, body = http(f"{URL}/functions/v1/estudia-mcp/.well-known/oauth-protected-resource")
meta = json.loads(body) if status == 200 else {}
expect(status == 200 and any(s.startswith(f"{URL}/auth/v1") for s in meta.get("authorization_servers", [])),
       f"publica qué servidor de OAuth usa ({status} {meta.get('authorization_servers')})")
status, _, _ = http(MCP, {"jsonrpc": "2.0", "id": 1, "method": "tools/list"}, "no-es-un-token")
expect(status == 401, f"con un token falso, 401 ({status})")

# Cuenta 1: protocolo y las tres herramientas.
init = mcp(T1, "initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "prueba", "version": "1"}})
expect("cita el minuto" in init["result"].get("instructions", ""), "initialize da las instrucciones")
tools = mcp(T1, "tools/list", {})["result"]["tools"]
expect(sorted(t["name"] for t in tools) == ["buscar", "leer_clase", "listar_clases"]
       and all(t["annotations"]["readOnlyHint"] for t in tools), "tres herramientas de solo lectura")
text, err = call(T1, "listar_clases", {})
expect(not err and f"id: {lid}" in text and "Derecho Civil" in text and "30:34" in text, f"listar_clases la encuentra: {text[:160]}")
text, err = call(T1, "leer_clase", {"id": lid})
expect(not err and "## Resumen\nUn contrato necesita" in text and "## Notas del alumno\nPreguntar en tutoría" in text,
       "leer_clase da resumen y notas")
text, err = call(T1, "leer_clase", {"id": lid, "parte": "transcripcion"})
expect("[0:00] Prof. Martín: Buenas tardes." in text and "[0:31] El segundo es el objeto." in text
       and "audio interrumpido" not in text, "leer_clase da la transcripción con minutos y sin cortes")
text, _ = call(T1, "buscar", {"texto": "OBJETO"})
expect(f"[{lid}]" in text and "0:31: El segundo es el objeto." in text and "(en resumen)" in text, f"buscar sin tildes: {text[:200]}")
text, _ = call(T1, "buscar", {"texto": "tutoria", "asignatura": "civil"})
expect("(en notas)" in text, "buscar en «Mis notas» con asignatura")

# Cuenta 2: no ve nada de la cuenta 1.
text, _ = call(T2, "listar_clases", {})
expect(text == "No hay clases.", f"la cuenta 2 no lista nada: {text[:80]}")
text, err = call(T2, "leer_clase", {"id": lid})
expect(err and "No encuentro esa clase" in text, "la cuenta 2 no puede leer la clase de la cuenta 1")
text, _ = call(T2, "buscar", {"texto": "objeto"})
expect(text == "Sin resultados.", "la cuenta 2 no encuentra nada")

# Quitada de la nube: el conector deja de verla.
status, _, body = http(f"{URL}/rest/v1/rpc/remove_lecture", {"lid": lid}, T1, {"Content-Profile": "estudia", "Accept-Profile": "estudia"})
text, _ = call(T1, "listar_clases", {})
expect(text == "No hay clases.", "quitada de la nube, el conector ya no la lista")

if problems:
    print(f"\nFALLAN {len(problems)}")
    sys.exit(1)
print("CONECTOR OK")
