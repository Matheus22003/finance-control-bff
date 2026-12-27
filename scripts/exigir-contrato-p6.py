import json, sys

ROTA = "/api/v1/friends/requests"
METODO = "post"
ESPERADO = "202"
ORIGEM = "201"

def falhar(msg):
    print(f"::error::{msg}")
    sys.exit(1)

caminho = sys.argv[1]
try:
    with open(caminho, encoding="utf-8") as f:
        spec = json.load(f)
except Exception as e:
    falhar(f"Nao consegui ler {caminho}: {e}")

op = (spec.get("paths") or {}).get(ROTA, {}).get(METODO)
if not op:
    falhar(f"{METODO.upper()} {ROTA} nao existe no contrato do head")

resp = op.get("responses") or {}
if ORIGEM in resp:
    falhar(f"{METODO.upper()} {ROTA} ainda declara {ORIGEM}: a retirada autorizada nao aconteceu como esperado")
if ESPERADO not in resp:
    falhar(f"{METODO.upper()} {ROTA} nao declara {ESPERADO}")
r = resp[ESPERADO]
if not isinstance(r, dict):
    falhar(f"{ESPERADO} de {METODO.upper()} {ROTA} nao e objeto inline (tem $ref?)")
if r.get("content"):
    tipos = ", ".join(sorted(r["content"].keys()))
    falhar(f"{ESPERADO} de {METODO.upper()} {ROTA} devolve corpo ({tipos}); tem de ser vazio")

print(f"OK: {METODO.upper()} {ROTA} retira {ORIGEM} e responde {ESPERADO} sem corpo")
