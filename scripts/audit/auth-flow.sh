#!/usr/bin/env bash
# 认证流程回归：登录、限速、强制改密、令牌失效、登出、用户/角色保护。
# 注意：这是“首次登录”场景脚本，需要 admin 处于初始密码 Admin@12345 且必须改密的状态。
# 重置方法：见 scripts/audit/reset-admin-initial.sh（登录一次后跑完本脚本，admin 密码会变为 Admin@123456）。
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: $2"; }
call(){ local token=$1 method=$2 path=$3 data=${4-}
  local args=(-sS -m 60 -o /tmp/af-body -w '%{http_code}' -X "$method" "$BASE$path")
  [ -n "$token" ] && args+=(-H "Authorization: Bearer $token")
  [ -n "$data" ] && args+=(-H 'Content-Type: application/json' -d "$data")
  CODE=$(curl "${args[@]}"); BODY=$(cat /tmp/af-body)
}
check(){ call "${2}" "${3}" "${4}" "${6-}"; if [ "$CODE" = "$5" ]; then ok "$1"; else bad "$1" "期望 $5 实际 $CODE $(head -c 160 /tmp/af-body)"; fi; }
pyget(){ python3 -c "$1" < /tmp/af-body 2>/dev/null; }

call "" GET /api/health; [ "$CODE" = 200 ] && ok "health 公开" || bad "health" "$CODE"
call "" GET /api/agents; [ "$CODE" = 401 ] && ok "未登录 401" || bad "未登录" "$CODE"
call bad GET /api/agents; [ "$CODE" = 401 ] && ok "伪造令牌 401" || bad "伪造令牌" "$CODE"
for i in 1 2 3 4 5; do call "" POST /api/auth/login '{"username":"ghost","password":"x"}'; done
call "" POST /api/auth/login '{"username":"ghost","password":"x"}'
[ "$CODE" = 429 ] && ok "登录限速 429" || bad "登录限速" "$CODE"

call "" POST /api/auth/login '{"username":"admin","password":"Admin@12345"}'
TOKEN=$(pyget 'import json,sys; print(json.load(sys.stdin)["token"])')
[ "$(pyget 'import json,sys; print(json.load(sys.stdin)["mustChangePassword"])')" = True ] && ok "首次登录要求改密" || bad "强制改密标记" "未设置"
check "改密前业务 API 403" "$TOKEN" GET /api/agents 403
check "改密前可读取 me" "$TOKEN" GET /api/auth/me 200
check "错误当前密码 400" "$TOKEN" POST /api/auth/change-password 400 '{"currentPassword":"wrong","newPassword":"Admin@123456"}'
check "弱密码 400" "$TOKEN" POST /api/auth/change-password 400 '{"currentPassword":"Admin@12345","newPassword":"short"}'
check "合法改密" "$TOKEN" POST /api/auth/change-password 200 '{"currentPassword":"Admin@12345","newPassword":"Admin@123456"}'
TOKEN2=$(pyget 'import json,sys; print(json.load(sys.stdin)["token"])')
call "$TOKEN" GET /api/agents; [ "$CODE" = 401 ] && ok "旧令牌失效" || bad "旧令牌" "$CODE"
check "新令牌可用" "$TOKEN2" GET /api/agents 200
call "$TOKEN2" POST /api/auth/logout; [ "$CODE" = 200 ] && ok "登出" || bad "登出" "$CODE"
call "$TOKEN2" GET /api/agents; [ "$CODE" = 401 ] && ok "登出后令牌撤销" || bad "登出撤销" "$CODE"
call "" POST /api/auth/login '{"username":"admin","password":"Admin@123456"}'
TOKEN=$(pyget 'import json,sys; print(json.load(sys.stdin)["token"])')
[ -n "$TOKEN" ] && ok "新密码重新登录" || bad "重新登录" "无令牌"

check "读取角色" "$TOKEN" GET /api/admin/roles 200
ROLE=$(python3 -c "import json;d=json.load(open('/tmp/af-body'));print([r['id'] for r in d['roles'] if r['name']=='viewer'][0])")
TEMPUSER="temp$RANDOM"
check "创建临时角色" "$TOKEN" POST /api/admin/roles 200 "{\"name\":\"temp-role$RANDOM\",\"displayName\":\"临时\",\"menuCodes\":[\"chat\",\"chat.use\"]}"
RID=$(python3 -c "import json;print(json.load(open('/tmp/af-body'))['id'])")
check "创建临时用户" "$TOKEN" POST /api/admin/users 200 "{\"username\":\"$TEMPUSER\",\"password\":\"Temp@12345\",\"roleIds\":[\"$RID\"],\"mustChangePassword\":false}"
UID_=$(python3 -c "import json;print(json.load(open('/tmp/af-body'))['user']['id'])")
call "" POST /api/auth/login "{\"username\":\"$TEMPUSER\",\"password\":\"Temp@12345\"}"
TEMP_TOKEN=$(pyget 'import json,sys; print(json.load(sys.stdin)["token"])')
[ -n "$TEMP_TOKEN" ] && ok "临时用户登录" || bad "临时用户登录" "无令牌"
check "临时用户仅对话" "$TEMP_TOKEN" GET /api/sessions 200
check "临时用户无配置权限" "$TEMP_TOKEN" GET /api/admin/models 403
check "禁用临时用户" "$TOKEN" PUT "/api/admin/users/$UID_" 200 '{"enabled":false}'
call "" POST /api/auth/login "{\"username\":\"$TEMPUSER\",\"password\":\"Temp@12345\"}"
[ "$CODE" = 403 ] && ok "禁用后登录 403" || bad "禁用登录" "$CODE"
check "重置临时用户密码" "$TOKEN" POST "/api/admin/users/$UID_/reset-password" 200 '{"newPassword":"Temp@54321"}'
call "$TEMP_TOKEN" GET /api/sessions; [ "$CODE" = 401 ] && ok "重置后旧令牌失效" || bad "重置旧令牌" "$CODE"
check "内置角色禁删" "$TOKEN" DELETE "/api/admin/roles/$ROLE" 400
check "自定义角色可删" "$TOKEN" DELETE "/api/admin/roles/$RID" 400
ADMIN_ID=$(call "$TOKEN" GET /api/auth/me; python3 -c "import json;print(json.load(open('/tmp/af-body'))['user']['id'])")
check "不能禁用自己" "$TOKEN" PUT "/api/admin/users/$ADMIN_ID" 400 '{"enabled":false}'
check "不能改自己角色" "$TOKEN" PUT "/api/admin/users/$ADMIN_ID" 400 "{\"roleIds\":[\"$ROLE\"]}"

echo; echo "结果：$PASS 通过 / $FAIL 失败"; [ "$FAIL" -eq 0 ] || exit 1
