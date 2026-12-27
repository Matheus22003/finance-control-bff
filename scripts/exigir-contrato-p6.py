import json, sys

ROTA = "/api/v1/friends/requests"
METODO = "post"
ESPERADO = "202"
ORIGEM = "201"
INVARIANTES = ("400", "429")

def falhar(msg):
    print(f"::error::{msg}")
    sys.exit(1)

def resolver(r, spec, vistos=()):
    """Segue $ref de #/components/responses ate obter o objeto inline.

    Limite declarado: se houver $ref E irmaos (ex. content) no mesmo objeto, seguimos o
    alvo e ignoramos os irmaos. O Reference Object do OpenAPI 3.1 tambem os ignora, salvo
    summary/description, portanto um leitor conforme nao veria esse corpo.
    """
    if not isinstance(r, dict) or "$ref" not in r:
        return r
    ref = r["$ref"]
    if ref in vistos:
        falhar(f"{ESPERADO} de {METODO.upper()} {ROTA} tem referencia circular ({ref})")
    prefixo = "#/components/responses/"
    if not isinstance(ref, str) or not ref.startswith(prefixo):
        falhar(f"{ESPERADO} de {METODO.upper()} {ROTA} usa um $ref nao resolvivel ({ref})")
    comps = spec.get("components")
    respostas = comps.get("responses") if isinstance(comps, dict) else None
    alvo = respostas.get(ref[len(prefixo):]) if isinstance(respostas, dict) else None
    if alvo is None:
        falhar(f"{ESPERADO} de {METODO.upper()} {ROTA} aponta para {ref}, que nao existe")
    return resolver(alvo, spec, vistos + (ref,))

caminho = sys.argv[1]
try:
    with open(caminho, encoding="utf-8") as f:
        spec = json.load(f)
except Exception as e:
    falhar(f"Nao consegui ler ou interpretar {caminho}: {e}")

if not isinstance(spec, dict):
    falhar(f"{caminho} nao e um documento OpenAPI: o topo e {type(spec).__name__}, devia ser objeto")

paths = spec.get("paths")
if not isinstance(paths, dict):
    falhar(f"{caminho} nao tem 'paths' como objeto (tem {type(paths).__name__}); nao e um contrato OpenAPI utilizavel")

rota = paths.get(ROTA)
if not isinstance(rota, dict):
    falhar(f"{METODO.upper()} {ROTA} nao existe no contrato do head")
op = rota.get(METODO)
if not isinstance(op, dict):
    falhar(f"{METODO.upper()} {ROTA} nao existe no contrato do head")

resp = op.get("responses")
if not isinstance(resp, dict):
    falhar(f"{METODO.upper()} {ROTA} nao tem 'responses' como objeto (tem {type(resp).__name__})")

if ORIGEM in resp:
    falhar(f"{METODO.upper()} {ROTA} ainda declara {ORIGEM}: a retirada autorizada nao aconteceu como esperado")
if ESPERADO not in resp:
    falhar(f"{METODO.upper()} {ROTA} nao declara {ESPERADO}")
r = resolver(resp[ESPERADO], spec)
if not isinstance(r, dict):
    falhar(f"{ESPERADO} de {METODO.upper()} {ROTA} nao e objeto (nem $ref resolvivel)")
if r.get("content"):
    tipos = ", ".join(sorted(r["content"].keys())) if isinstance(r["content"], dict) else "?"
    falhar(f"{ESPERADO} de {METODO.upper()} {ROTA} devolve corpo ({tipos}); tem de ser vazio")
for codigo in INVARIANTES:
    if codigo not in resp:
        falhar(f"{METODO.upper()} {ROTA} perdeu a resposta {codigo}, que a excecao nao cobre")

print(f"OK: {METODO.upper()} {ROTA} retira {ORIGEM}, responde {ESPERADO} sem corpo e mantem {'/'.join(INVARIANTES)}")
