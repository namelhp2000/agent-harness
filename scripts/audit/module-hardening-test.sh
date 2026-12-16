#!/usr/bin/env bash
# 模块加固专项：会话归属（/api/chat）、审批跨用户隔离、配置热重载、健康检查。
# 用法：BASE=http://localhost:5170 ADMIN_PASS=... ./scripts/audit/module-hardening-test.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASS=${ADMIN_PASS:-Admin@123456}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: $2"; }
call(){ local token=$1 method=$2 path=$3 data=${4-}
  local args=(-sS -m 90 -o /tmp/mh-body -w '%{http_code}' -X "$method" "$BASE$path")
  [ -n "$token" ] && args+=(-H "Authorization: Bearer $token")
  [ -n "$data" ] && args+=(-H 'Content-Type: application/json' -d "$data")
  CODE=$(curl "${args[@]}"); BODY=$(cat /tmp/mh-body)
}
check(){ call "${2}" "${3}" "${4}" "${6-}"; if [ "$CODE" = "$5" ]; then ok "$1"; else bad "$1" "期望 $5 实际 $CODE $(head -c 200 /tmp/mh-body)"; fi; }
jget(){ python3 -c "$1" < /tmp/mh-body 2>/dev/null; }
login(){ local user=$1 pass=$2
  call "" POST /api/auth/login "{\"username\":\"$user\",\"password\":\"$pass\"}"
  TOKEN=$(jget 'import json,sys;print(json.load(sys.stdin).get("token",""))')
}
sse_chat(){ local token=$1 text=$2 out=$3
  curl -sS -N -m 90 -X POST "$BASE/api/chat" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
    -d "{\"message\":\"$text\",\"agent\":\"default\"}" > "$out"
  sed -n '/^event: done$/{n;p;}' "$out" | sed 's/^data: //' | python3 -c 'import json,sys;
raw=sys.stdin.read().strip()
print(json.loads(raw).get("sessionId","") if raw else "")' 2>/dev/null
}
stamp=$RANDOM$RANDOM
SELFUSER="scope$stamp"
SELFROLE="scope-role-$stamp"

echo "== 1. 会话归属：/api/chat 不能写入他人会话 =="
login "$ADMIN_USER" "$ADMIN_PASS"; AT=$TOKEN
[ -n "$AT" ] && ok "管理员登录" || bad "管理员登录" "$BODY"
SID_A=$(sse_chat "$AT" "会话归属测试：管理员私有会话" /tmp/mh-sse-a.txt)
[ -n "$SID_A" ] && ok "管理员创建会话 $SID_A" || bad "管理员会话" "$(head -c 160 /tmp/mh-sse-a.txt)"

check "创建仅本人角色" "$AT" POST /api/admin/roles 200 "{\"name\":\"$SELFROLE\",\"displayName\":\"仅本人\",\"menuCodes\":[\"chat\",\"chat.use\"],\"dataScope\":\"self\"}"
SELFROLE_ID=$(jget 'import json,sys;print(json.load(sys.stdin)["id"])')
check "创建仅本人用户" "$AT" POST /api/admin/users 200 "{\"username\":\"$SELFUSER\",\"password\":\"Scope@12345\",\"roleIds\":[\"$SELFROLE_ID\"],\"mustChangePassword\":false}"
login "$SELFUSER" "Scope@12345"; SELF_TOKEN=$TOKEN
[ -n "$SELF_TOKEN" ] && ok "仅本人用户登录" || bad "仅本人登录" "$BODY"

call "$AT" GET "/api/sessions/$SID_A"
COUNT_BEFORE=$(jget 'import json,sys;print(json.load(sys.stdin).get("messageCount",-1))')
check "self 用户向他人会话发消息被拒绝" "$SELF_TOKEN" POST /api/chat 403 "{\"message\":\"越权写入\",\"agent\":\"default\",\"sessionId\":\"$SID_A\"}"
call "$AT" GET "/api/sessions/$SID_A"
COUNT_AFTER=$(jget 'import json,sys;print(json.load(sys.stdin).get("messageCount",-1))')
[ "$COUNT_BEFORE" = "$COUNT_AFTER" ] && ok "被拒绝的对话未写入他人会话（$COUNT_BEFORE 条）" || bad "会话被污染" "$COUNT_BEFORE -> $COUNT_AFTER"
call "$SELF_TOKEN" GET /api/sessions
HAS_OTHER=$(python3 -c "import json;d=json.load(open('/tmp/mh-body'));print('yes' if any(x['sessionId']=='$SID_A' for x in d) else 'no')")
[ "$HAS_OTHER" = no ] && ok "self 会话列表不含他人会话" || bad "列表隔离" "$BODY"

echo "== 2. 审批跨用户隔离 =="
check "审批模式设为 readonly" "$AT" POST /api/approval-mode 200 '{"mode":"readonly"}'
curl -sS -N -m 120 -X POST "$BASE/api/chat" -H "Authorization: Bearer $AT" -H 'Content-Type: application/json' \
  -d '{"message":"帮我写个文件","agent":"default"}' > /tmp/mh-sse-b.txt &
CHAT_PID=$!
CALL_ID=""; PENDING_SID=""
for _ in $(seq 1 60); do
  call "$AT" GET /api/approvals
  if [ "$(jget 'import json,sys;d=json.load(sys.stdin);print(len(d) if isinstance(d,list) else 0)')" != "0" ]; then
    CALL_ID=$(jget 'import json,sys;d=json.load(sys.stdin);print(d[0]["callId"] if d else "")')
    PENDING_SID=$(jget 'import json,sys;d=json.load(sys.stdin);print(d[0].get("sessionId") or "" if d else "")')
    break
  fi
  sleep 0.5
done
[ -n "$CALL_ID" ] && ok "管理员看到待审批调用" || bad "待审批" "$BODY"

call "$SELF_TOKEN" GET /api/approvals
VISIBLE=$(jget 'import json,sys;d=json.load(sys.stdin);print(len(d) if isinstance(d,list) else -1)')
[ "$VISIBLE" = 0 ] && ok "self 用户看不到他人待审批" || bad "审批列表隔离" "$BODY"
check "self 用户处理他人审批 403" "$SELF_TOKEN" POST "/api/approvals/$CALL_ID" 403 '{"approved":true,"scope":"once"}'
check "管理员批准工具调用" "$AT" POST "/api/approvals/$CALL_ID" 200 '{"approved":true,"scope":"once"}'
wait "$CHAT_PID" 2>/dev/null
grep -q '^event: done$' /tmp/mh-sse-b.txt && ok "审批后运行正常结束" || bad "运行未结束" "$(head -c 200 /tmp/mh-sse-b.txt)"
B_SID=$(sed -n '/^event: done$/{n;p;}' /tmp/mh-sse-b.txt | sed 's/^data: //' | python3 -c 'import json,sys;raw=sys.stdin.read().strip();print(json.loads(raw).get("sessionId","") if raw else "")' 2>/dev/null)

echo "== 3. 配置热重载 =="
check "热重载接口" "$AT" POST /api/admin/reload 200 '{}'
APPLIED=$(jget 'import json,sys;print(json.load(sys.stdin).get("applied"))')
[ "$APPLIED" = True ] && ok "热重载已应用" || bad "热重载应用" "$BODY"
call "$AT" GET /api/health
[ "$CODE" = 200 ] && [ "$(jget 'import json,sys;print(json.load(sys.stdin).get("database",{}).get("schemaVersion"))')" -ge 7 ] && ok "重载后 health/schema 正常" || bad "重载后 health" "$BODY"
call "$AT" GET /api/config
[ "$CODE" = 200 ] && ok "重载后配置快照可读" || bad "配置快照" "$CODE"

echo "== 4. 清理与回归 =="
call "$AT" GET /api/sessions
[ "$CODE" = 200 ] && ok "会话列表" || bad "会话列表" "$CODE"
call "$AT" DELETE "/api/sessions/$SID_A" >/dev/null 2>&1 || true
[ -n "$B_SID" ] && call "$AT" DELETE "/api/sessions/$B_SID" >/dev/null 2>&1 || true
rm -f /workspace/mock-demo.txt /workspace/workspace/mock-demo.txt 2>/dev/null || true
ok "测试清理完成"

echo; echo "结果：$PASS 通过 / $FAIL 失败"; [ "$FAIL" -eq 0 ] || exit 1
