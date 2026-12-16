#!/usr/bin/env bash
# 安全专项回归：安全响应头、CORS、配置脱敏、路径遍历、未授权访问、令牌缓存。
# 用法：BASE=http://localhost:5170 ADMIN_PASSWORD=Admin@123456 ./scripts/audit/security-audit.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASSWORD=${ADMIN_PASSWORD:-Admin@123456}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: $2"; }

login(){
  local body
  body=$(curl -sS -m 10 -X POST "$BASE/api/auth/login" \
    -H 'Content-Type: application/json' \
    -d "{\"username\":\"$ADMIN_USER\",\"password\":\"$1\"}")
  python3 -c 'import json,sys;print(json.load(sys.stdin).get("token",""))' <<<"$body" 2>/dev/null
}

TOKEN=$(login "$ADMIN_PASSWORD")
if [ -z "$TOKEN" ] && [ "$ADMIN_PASSWORD" != "Admin@12345" ]; then
  TOKEN=$(login "Admin@12345")
fi
if [ -z "$TOKEN" ]; then
  bad "管理员登录" "无法获取令牌（请先 reset-admin-initial 或传入 ADMIN_PASSWORD）"
fi

echo "== 1. 安全响应头 =="
HEADERS=$(curl -sS -m 10 -D - -o /dev/null "$BASE/")
grep -qi '^X-Content-Type-Options: nosniff' <<<"$HEADERS" && ok "X-Content-Type-Options" || bad "X-Content-Type-Options" "缺失"
grep -qi '^X-Frame-Options: DENY' <<<"$HEADERS" && ok "X-Frame-Options" || bad "X-Frame-Options" "缺失"
grep -qi '^Referrer-Policy: no-referrer' <<<"$HEADERS" && ok "Referrer-Policy" || bad "Referrer-Policy" "缺失"
grep -qi '^Content-Security-Policy:.*default-src' <<<"$HEADERS" && ok "Content-Security-Policy" || bad "Content-Security-Policy" "缺失"
grep -qi '^X-Permitted-Cross-Domain-Policies: none' <<<"$HEADERS" && ok "X-Permitted-Cross-Domain-Policies" || bad "X-Permitted-Cross-Domain-Policies" "缺失"

echo "== 2. 错误响应也带头部 =="
ERR_HEADERS=$(curl -sS -m 10 -D - -o /dev/null "$BASE/api/does-not-exist")
grep -qi '^X-Content-Type-Options: nosniff' <<<"$ERR_HEADERS" && ok "404 带安全头" || bad "404 安全头" "缺失"

echo "== 3. CORS 默认拒绝未知来源 =="
CORS=$(curl -sS -m 10 -D - -o /dev/null -H 'Origin: https://evil.example' "$BASE/api/health")
if grep -qi '^Access-Control-Allow-Origin:' <<<"$CORS"; then
  bad "CORS 未知来源" "不应返回 Access-Control-Allow-Origin"
else
  ok "CORS 未放行未知来源"
fi

echo "== 4. 未授权访问 =="
for path in /api/agents /api/config /api/admin/users /api/admin/logs/errors; do
  CODE=$(curl -sS -m 10 -o /dev/null -w '%{http_code}' "$BASE$path")
  [ "$CODE" = 401 ] && ok "$path 未登录 401" || bad "$path 未登录" "期望 401 实际 $CODE"
done

echo "== 5. 敏感文件不可通过静态托管读取 =="
JWT_BODY=$(curl -sS -m 10 "$BASE/.harness/jwt.key")
if grep -q 'BEGIN\|eyJ' <<<"$JWT_BODY"; then
  bad "jwt.key 泄露" "静态回退返回了密钥内容"
else
  ok "jwt.key 不可读"
fi

echo "== 6. 配置快照脱敏 =="
if [ -n "$TOKEN" ]; then
  curl -sS -m 15 -H "Authorization: Bearer $TOKEN" -o /tmp/sec-config.json "$BASE/api/config"
  python3 - <<'PY'
import json
try:
    d = json.load(open('/tmp/sec-config.json'))
except Exception as e:
    print('FAIL 配置快照 JSON 解析 :: %s' % e); raise SystemExit(1)
cs = ((d.get('config') or {}).get('database') or {}).get('connectionString', '')
conn = (d.get('database') or {}).get('connection', '')
bad = ('password=' in cs.lower() and 'password=***' not in cs.lower()) or ('password=' in str(conn).lower() and 'password=***' not in str(conn).lower())
if bad:
    print('FAIL 配置快照脱敏 :: %s / %s' % (cs, conn)); raise SystemExit(1)
print('PASS 配置快照不含明文密码')
PY
  if [ $? -eq 0 ]; then PASS=$((PASS+1)); else FAIL=$((FAIL+1)); fi
else
  bad "配置快照脱敏" "无令牌"
fi

echo "== 7. 技能文件路径遍历 =="
if [ -n "$TOKEN" ]; then
  for p in '../../.harness/jwt.key' '..%2f..%2f.harness%2fjwt.key' '/etc/passwd'; do
    CODE=$(curl -sS -m 10 -o /tmp/sec-skill.json -w '%{http_code}' \
      -H "Authorization: Bearer $TOKEN" \
      "$BASE/api/skills/workspace-inspector/file?path=$p")
    [ "$CODE" = 400 ] && ok "技能路径拒绝：$p" || bad "技能路径：$p" "期望 400 实际 $CODE $(head -c 120 /tmp/sec-skill.json)"
  done
else
  bad "技能路径遍历" "无令牌"
fi

echo "== 8. 登录响应禁止缓存 =="
LOGIN_HEADERS=$(curl -sS -m 10 -D - -o /dev/null -X POST "$BASE/api/auth/login" \
  -H 'Content-Type: application/json' \
  -d '{"username":"ghost","password":"x"}')
grep -qi '^Cache-Control: no-store' <<<"$LOGIN_HEADERS" && ok "登录响应 no-store" || bad "登录响应缓存" "缺少 Cache-Control: no-store"

echo
echo "结果：$PASS 通过 / $FAIL 失败"
[ "$FAIL" -eq 0 ]
