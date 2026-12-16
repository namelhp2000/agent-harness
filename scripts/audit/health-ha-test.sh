#!/usr/bin/env bash
# 健康检查 / 就绪探针专项：/api/health、/api/health/live、/api/health/ready。
# 用法：BASE=http://localhost:5170 ./scripts/audit/health-ha-test.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: $2"; }
call(){ local token=$1 method=$2 path=$3
  local args=(-sS -m 15 -o /tmp/ha-body -w '%{http_code}' -X "$method" "$BASE$path")
  [ -n "$token" ] && args+=(-H "Authorization: Bearer $token")
  CODE=$(curl "${args[@]}"); BODY=$(cat /tmp/ha-body)
}
jget(){ python3 -c "$1" < /tmp/ha-body 2>/dev/null; }

echo "== 1. 详细健康检查 =="
call "" GET /api/health
[ "$CODE" = 200 ] && ok "health 200" || bad "health 状态码" "$CODE $(head -c 160 /tmp/ha-body)"
[ "$(jget 'import json,sys;print(json.load(sys.stdin).get("status",""))')" = ok ] && ok "health status=ok" || bad "health status" "$(head -c 160 /tmp/ha-body)"
[ -n "$(jget 'import json,sys;print(json.load(sys.stdin).get("instance",""))')" ] && ok "health 包含 instance" || bad "health instance" "为空"
[ "$(jget 'import json,sys;print(1 if int(json.load(sys.stdin).get("startupMs",-1))>=0 else 0)')" = 1 ] && ok "health 包含 startupMs" || bad "health startupMs" "缺失或为负"
[ "$(jget 'import json,sys;print(1 if int(json.load(sys.stdin).get("uptimeSeconds",-1))>=0 else 0)')" = 1 ] && ok "health 包含 uptimeSeconds" || bad "health uptime" "缺失或为负"
[ "$(jget 'import json,sys;d=json.load(sys.stdin);print(1 if (d.get("database") or {}).get("schemaVersion",0)>=10 else 0)')" = 1 ] && ok "health database.schemaVersion>=10" || bad "health schema" "$(head -c 160 /tmp/ha-body)"

echo "== 2. 存活探针 =="
call "" GET /api/health/live
[ "$CODE" = 200 ] && ok "live 200" || bad "live 状态码" "$CODE"
[ "$(jget 'import json,sys;print(json.load(sys.stdin).get("status",""))')" = alive ] && ok "live status=alive" || bad "live status" "$(head -c 160 /tmp/ha-body)"

echo "== 3. 就绪探针 =="
call "" GET /api/health/ready
[ "$CODE" = 200 ] && ok "ready 200" || bad "ready 状态码" "$CODE $(head -c 160 /tmp/ha-body)"
[ "$(jget 'import json,sys;print(json.load(sys.stdin).get("status",""))')" = ready ] && ok "ready status=ready" || bad "ready status" "$(head -c 160 /tmp/ha-body)"
DBCHECK=$(jget 'import json,sys;print((json.load(sys.stdin).get("checks") or {}).get("database",""))')
[ "$DBCHECK" = ok ] || [ "$DBCHECK" = skipped ] && ok "ready checks.database=$DBCHECK" || bad "ready database" "$DBCHECK"

echo "== 4. 探针公开，不要求登录 =="
for p in /api/health /api/health/live /api/health/ready; do
  call "invalid-token" GET "$p"
  [ "$CODE" = 200 ] && ok "$p 无效令牌仍可访问" || bad "$p 公开性" "$CODE"
done

echo
echo "结果：$PASS 通过 / $FAIL 失败"
[ "$FAIL" -eq 0 ]
