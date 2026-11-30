#!/usr/bin/env bash
# Teste de ponta a ponta do painel (API). Roda contra um servidor já em execução:
#   tests/smoke.sh http://127.0.0.1:8480 /caminho/da/pasta/compartilhada
# A pasta informada precisa ser a mesma passada ao servidor em --pasta, e começar vazia.
set -u
URL="${1:-http://127.0.0.1:8480}"
SHARE="${2:?informe a pasta compartilhada}"
JAR="$(mktemp)"
PASS=0; FAIL=0

ok()   { PASS=$((PASS+1)); echo "  OK     $1"; }
bad()  { FAIL=$((FAIL+1)); echo "  FALHOU $1 -> $2"; }
expect_code() { # descrição, código esperado, código obtido
  if [ "$2" = "$3" ]; then ok "$1"; else bad "$1" "esperado $2, obtido $3"; fi
}
req() { # método caminho [corpo] -> imprime "código|corpo"
  local method="$1" path="$2" body="${3:-}"
  if [ -n "$body" ]; then
    curl -s -m 20 -o /tmp/smoke_body -w "%{http_code}" -X "$method" -b "$JAR" -c "$JAR" -H "X-Painel: 1" -H "Content-Type: application/json" -d "$body" "$URL$path"
  else
    curl -s -m 20 -o /tmp/smoke_body -w "%{http_code}" -X "$method" -b "$JAR" -c "$JAR" -H "X-Painel: 1" "$URL$path"
  fi
}
json() { python3 -c "import sys,json; d=json.load(open('/tmp/smoke_body')); print($1)"; }

echo "== Primeiro acesso e proteções =="
code=$(req GET /api/setup-needed); expect_code "setup necessário" 200 "$code"
[ "$(json "d['needed']")" = "True" ] && ok "sistema novo pede configuração" || bad "sistema novo pede configuração" "$(cat /tmp/smoke_body)"
code=$(req GET /api/users); expect_code "sem login, a API recusa" 401 "$code"
code=$(curl -s -o /dev/null -w "%{http_code}" -X POST -H "Content-Type: application/json" -d '{"name":"x","password":"y"}' "$URL/api/login"); expect_code "POST sem o cabeçalho de segurança é recusado" 400 "$code"
code=$(curl -s -o /dev/null -w "%{http_code}" -H "Host: servidor-falso.com" "$URL/"); expect_code "Host estranho é recusado" 400 "$code"
code=$(req POST /api/setup '{"name":"admin","password":"curta"}'); expect_code "senha curta recusada na criação do administrador" 400 "$code"
code=$(req POST /api/setup '{"name":"admin","password":"senha-do-admin-123"}'); expect_code "cria o administrador" 200 "$code"
code=$(req POST /api/setup '{"name":"outro","password":"senha-do-outro-123"}'); expect_code "configuração inicial não roda duas vezes" 403 "$code"

echo "== Login =="
code=$(req POST /api/login '{"name":"admin","password":"errada-errada"}'); expect_code "senha errada" 401 "$code"
code=$(req POST /api/login '{"name":"admin","password":"senha-do-admin-123"}'); expect_code "login do administrador" 200 "$code"
grep -q "HttpOnly" "$JAR" && ok "cookie de sessão é HttpOnly" || bad "cookie de sessão é HttpOnly" "$(cat "$JAR")"
code=$(req GET /api/me); expect_code "sessão válida" 200 "$code"

echo "== Usuários =="
code=$(req POST /api/users '{"name":"maria","password":"senha-da-maria-123","isAdmin":false}'); expect_code "cria usuário comum" 200 "$code"
code=$(req POST /api/users '{"name":"maria","password":"senha-da-maria-123","isAdmin":false}'); expect_code "nome repetido recusado" 400 "$code"
code=$(req POST /api/users '{"name":"joao","password":"123","isAdmin":false}'); expect_code "senha curta recusada" 400 "$code"
code=$(req POST /api/users/maria/folders '{"folder":"Financeiro","level":"Edit"}'); expect_code "libera pasta" 200 "$code"
code=$(req POST /api/users/maria/remote '{"value":true}'); expect_code "libera acesso de fora" 200 "$code"
code=$(req GET /api/users); expect_code "lista usuários" 200 "$code"
[ "$(json "[u['name'] for u in d if u['name']=='maria'][0]")" = "maria" ] && ok "maria está na lista" || bad "maria está na lista" "$(cat /tmp/smoke_body)"
grep -q -i "passwordHash\|pbkdf2" /tmp/smoke_body && bad "a lista não vaza hash de senha" "hash apareceu" || ok "a lista não vaza hash de senha"
code=$(req POST /api/users/admin/enabled '{"value":false}'); expect_code "administrador não bloqueia a si mesmo" 400 "$code"
code=$(req DELETE /api/users/admin); expect_code "administrador não remove a si mesmo" 400 "$code"

OTHER="$(mktemp)"
code=$(curl -s -o /tmp/smoke_body -w "%{http_code}" -c "$OTHER" -X POST -H "X-Painel: 1" -H "Content-Type: application/json" -d '{"name":"maria","password":"senha-da-maria-123"}' "$URL/api/login")
expect_code "usuário comum não entra no painel" 403 "$code"
code=$(curl -s -o /dev/null -w "%{http_code}" -b "$OTHER" -H "X-Painel: 1" "$URL/api/users"); expect_code "e não consegue usar a API" 401 "$code"

echo "== Arquivos, lixeira e versões (varredura real da pasta) =="
mkdir -p "$SHARE/Financeiro"
printf 'balanço 2026 — versão 1' > "$SHARE/Financeiro/balanço.txt"
printf 'nome malicioso' > "$SHARE/<img src=x onerror=alert(1)>.txt"
sleep 4
code=$(req POST /api/sync); expect_code "varredura manual" 200 "$code"
code=$(req GET /api/status); expect_code "estado do servidor" 200 "$code"
[ "$(json "d['liveFiles']")" = "2" ] && ok "dois arquivos acompanhados" || bad "dois arquivos acompanhados" "$(cat /tmp/smoke_body)"
code=$(req GET "/api/history?action=Created"); expect_code "histórico filtrado" 200 "$code"
[ "$(json "len(d)")" = "2" ] && ok "dois 'criado' no histórico" || bad "dois 'criado' no histórico" "$(cat /tmp/smoke_body)"

printf 'balanço 2026 — versão 2, corrigida' > "$SHARE/Financeiro/balanço.txt"
sleep 4; req POST /api/sync >/dev/null
code=$(req GET "/api/versions?path=Financeiro%2Fbalan%C3%A7o.txt"); expect_code "lista versões" 200 "$code"
[ "$(json "len(d)")" = "2" ] && ok "duas versões guardadas" || bad "duas versões guardadas" "$(cat /tmp/smoke_body)"
OLD_ID=$(json "d[-1]['id']")

rm "$SHARE/Financeiro/balanço.txt"
req POST /api/sync >/dev/null
code=$(req GET /api/trash); expect_code "lista a lixeira" 200 "$code"
[ "$(json "len(d)")" = "1" ] && ok "arquivo apagado está na lixeira" || bad "arquivo apagado está na lixeira" "$(cat /tmp/smoke_body)"
TRASH_ID=$(json "d[0]['id']")
code=$(req POST "/api/trash/$TRASH_ID/restore"); expect_code "restaura da lixeira" 200 "$code"
[ "$(cat "$SHARE/Financeiro/balanço.txt")" = "balanço 2026 — versão 2, corrigida" ] && ok "conteúdo restaurado idêntico" || bad "conteúdo restaurado idêntico" "$(cat "$SHARE/Financeiro/balanço.txt" 2>&1)"
code=$(req POST "/api/versions/$OLD_ID/restore"); expect_code "restaura a versão antiga" 200 "$code"
[ "$(cat "$SHARE/Financeiro/balanço (restaurado).txt")" = "balanço 2026 — versão 1" ] && ok "versão antiga restaurada com nome novo" || bad "versão antiga restaurada com nome novo" "$(ls "$SHARE/Financeiro")"
sleep 4; req POST /api/sync >/dev/null
code=$(req GET "/api/history?action=Created&limit=50"); 
[ "$(json "len(d)")" = "2" ] && ok "restaurar não gera 'criado' duplicado" || bad "restaurar não gera 'criado' duplicado" "$(json "[(e['path']) for e in d]")"

rm "$SHARE/Financeiro/balanço.txt"; req POST /api/sync >/dev/null
code=$(req POST /api/trash/empty); expect_code "administrador esvazia a lixeira" 200 "$code"
code=$(req GET /api/trash); [ "$(json "len(d)")" = "0" ] && ok "lixeira vazia" || bad "lixeira vazia" "$(cat /tmp/smoke_body)"
code=$(req GET "/api/history?limit=1000"); 
python3 - <<'PY' && ok "nome de arquivo malicioso chega como texto (a tela usa textContent)" || bad "nome malicioso" "não encontrado"
import json
d=json.load(open('/tmp/smoke_body'))
assert any('<img src=x onerror=alert(1)>.txt' == e['path'] for e in d)
PY

echo "== Sair =="
code=$(req POST /api/logout); expect_code "logout" 200 "$code"
code=$(req GET /api/users); expect_code "depois de sair, a API recusa" 401 "$code"

rm -f "$JAR" "$OTHER" /tmp/smoke_body
echo; echo "$PASS aprovados, $FAIL reprovados."
[ "$FAIL" -eq 0 ]
