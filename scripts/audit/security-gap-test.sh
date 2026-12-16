#!/usr/bin/env bash
# 权限能力差距补齐后的专项验证：刷新令牌、会话列表、登出全部、持久化锁定、
# 密码历史、角色继承、数据范围、认证/权限审计、默认拒绝。
# 用法：BASE=http://localhost:5170 ADMIN_PASS=... ./scripts/audit/security-gap-test.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASS=${ADMIN_PASS:-Admin@123456}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: $2"; }
call(){ local token=$1 method=$2 path=$3 data=${4-}
  local args=(-sS -m 90 -o /tmp/sg-body -w '%{http_code}' -X "$method" "$BASE$path")
  [ -n "$token" ] && args+=(-H "Authorization: Bearer $token")
  [ -n "$data" ] && args+=(-H 'Content-Type: application/json' -d "$data")
  CODE=$(curl "${args[@]}"); BODY=$(cat /tmp/sg-body)
}
check(){ call "${2}" "${3}" "${4}" "${6-}"; if [ "$CODE" = "$5" ]; then ok "$1"; else bad "$1" "期望 $5 实际 $CODE $(head -c 200 /tmp/sg-body)"; fi; }
jget(){ python3 -c "$1" < /tmp/sg-body 2>/dev/null; }
login(){ local user=$1 pass=$2
  call "" POST /api/auth/login "{\"username\":\"$user\",\"password\":\"$pass\"}"
  TOKEN=$(jget 'import json,sys;print(json.load(sys.stdin).get("token",""))')
  REFRESH=$(jget 'import json,sys;print(json.load(sys.stdin).get("refreshToken",""))')
}
sse_chat(){ local token=$1 text=$2
  curl -sS -N -m 90 -X POST "$BASE/api/chat" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
    -d "{\"message\":\"$text\",\"agent\":\"default\"}" > /tmp/sg-sse.txt
  python3 - <<'PY'
import json
lines=open('/tmp/sg-sse.txt',encoding='utf-8').read().splitlines()
for i,l in enumerate(lines):
    if l.strip()=='event: done':
        try:
            print(json.loads(lines[i+1].strip()[5:].strip()).get('sessionId',''))
        except Exception:
            print('')
        break
PY
}
stamp=$RANDOM$RANDOM
TMPUSER_CHILD="child$stamp"
TMPUSER_SELF="self$stamp"
TMPUSER_LOCK="lock$stamp"
TMPUSER_HIST="hist$stamp"

echo "== 1. 认证与刷新令牌 =="
call "" GET /api/health
[ "$(jget 'import json,sys;print(json.load(sys.stdin)["database"]["schemaVersion"])')" -ge 6 ] && ok "schema v6" || bad "schema" "$BODY"
login "$ADMIN_USER" "$ADMIN_PASS"
AT=$TOKEN; RT=$REFRESH
[ -n "$AT" ] && ok "管理员登录返回访问令牌" || bad "管理员登录" "$BODY"
[ -n "$RT" ] && ok "登录返回刷新令牌" || bad "刷新令牌" "$BODY"
[ "$(jget 'import json,sys;print(json.load(sys.stdin).get("dataScope",""))')" = all ] && ok "管理员数据范围 all" || bad "dataScope" "$BODY"
check "当前用户包含 sessionId" "$AT" GET /api/auth/me 200
[ -n "$(jget 'import json,sys;print(json.load(sys.stdin)["user"]["username"])')" ] && ok "me 返回用户" || bad "me" "$BODY"
check "会话列表" "$AT" GET /api/auth/sessions 200
[ "$(jget 'import json,sys;d=json.load(sys.stdin);print(sum(1 for x in d["sessions"] if x["current"]))')" -ge 1 ] && ok "会话列表标记本机" || bad "本机标记" "$BODY"

call "" POST /api/auth/refresh "{\"refreshToken\":\"$RT\"}"
NEW_AT=$(jget 'import json,sys;print(json.load(sys.stdin).get("token",""))')
NEW_RT=$(jget 'import json,sys;print(json.load(sys.stdin).get("refreshToken",""))')
[ "$CODE" = 200 ] && [ -n "$NEW_AT" ] && [ -n "$NEW_RT" ] && ok "刷新令牌成功并轮换" || bad "刷新令牌" "$CODE $(head -c 160 /tmp/sg-body)"
[ "$NEW_RT" != "$RT" ] && ok "刷新令牌已轮换" || bad "刷新轮换" "新旧相同"
call "" POST /api/auth/refresh "{\"refreshToken\":\"$RT\"}"
[ "$CODE" = 401 ] && ok "旧刷新令牌重放被拒绝" || bad "旧刷新令牌" "$CODE"
AT=$NEW_AT

echo "== 2. 会话撤销与登出全部 =="
login "$ADMIN_USER" "$ADMIN_PASS"; TOKEN_B=$TOKEN; REFRESH_B=$REFRESH
call "$AT" GET /api/auth/sessions
SID_B=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));print(next((x['id'] for x in d['sessions'] if not x['current']),''))")
[ -n "$SID_B" ] && ok "存在第二个登录会话" || bad "第二会话" "$BODY"
check "撤销第二个会话" "$AT" DELETE "/api/auth/sessions/$SID_B" 200
call "$TOKEN_B" GET /api/auth/me; [ "$CODE" = 401 ] && ok "被撤销会话的访问令牌立即失效" || bad "撤销令牌" "$CODE"
call "" POST /api/auth/refresh "{\"refreshToken\":\"$REFRESH_B\"}"; [ "$CODE" = 401 ] && ok "被撤销会话的刷新令牌失效" || bad "撤销刷新" "$CODE"

echo "== 3. 默认拒绝与接口鉴权 =="
check "未登记的 /api/admin 路径默认拒绝" "$AT" GET /api/admin/not-registered 403
call "$AT" GET /api/admin/not-registered; [ "$(jget 'import json,sys;print(json.load(sys.stdin).get("code",""))')" = unmapped_endpoint ] && ok "默认拒绝返回 unmapped_endpoint" || bad "默认拒绝码" "$BODY"
check "已登记接口正常" "$AT" GET /api/admin/database 200
check "认证接口只需登录" "$AT" GET /api/auth/me 200

echo "== 4. 角色继承 =="
PARENT="base-$stamp"; CHILD="child-$stamp"
check "创建父角色" "$AT" POST /api/admin/roles 200 "{\"name\":\"$PARENT\",\"displayName\":\"基础只读\",\"menuCodes\":[\"chat\",\"chat.use\",\"profile\"],\"dataScope\":\"all\"}"
PARENT_ID=$(jget 'import json,sys;print(json.load(sys.stdin)["id"])')
check "创建子角色并继承父角色" "$AT" POST /api/admin/roles 200 "{\"name\":\"$CHILD\",\"displayName\":\"子角色\",\"menuCodes\":[],\"parentRoleIds\":[\"$PARENT_ID\"],\"dataScope\":\"all\"}"
CHILD_ID=$(jget 'import json,sys;print(json.load(sys.stdin)["id"])')
check "创建继承用户" "$AT" POST /api/admin/users 200 "{\"username\":\"$TMPUSER_CHILD\",\"password\":\"Child@12345\",\"roleIds\":[\"$CHILD_ID\"],\"mustChangePassword\":false}"
login "$TMPUSER_CHILD" "Child@12345"; CHILD_TOKEN=$TOKEN
call "$CHILD_TOKEN" GET /api/auth/me
HAS_CHAT=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));print('yes' if 'chat.use' in d['permissions'] and 'profile' in d['permissions'] else 'no')")
[ "$HAS_CHAT" = yes ] && ok "子角色继承父角色权限" || bad "继承权限" "未继承"
check "预览子角色" "$AT" GET "/api/admin/roles/$CHILD_ID/preview" 200
PARENT_OK=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'))['role'];print('yes' if '$PARENT_ID' in d.get('parentRoleIds',[]) and 'chat.use' in d['codes'] else 'no')")
[ "$PARENT_OK" = yes ] && ok "角色预览包含继承菜单与父角色" || bad "继承预览" "$BODY"
check "继承形成环被拒绝" "$AT" PUT "/api/admin/roles/$PARENT_ID" 400 "{\"parentRoleIds\":[\"$CHILD_ID\"]}"

echo "== 5. 数据范围（会话行级隔离） =="
SELF="self-$stamp"
check "创建仅本人角色" "$AT" POST /api/admin/roles 200 "{\"name\":\"$SELF\",\"displayName\":\"仅本人\",\"menuCodes\":[\"chat\",\"chat.use\"],\"dataScope\":\"self\"}"
SELF_ID=$(jget 'import json,sys;print(json.load(sys.stdin)["id"])')
check "创建仅本人用户" "$AT" POST /api/admin/users 200 "{\"username\":\"$TMPUSER_SELF\",\"password\":\"Self@12345\",\"roleIds\":[\"$SELF_ID\"],\"mustChangePassword\":false}"
login "$TMPUSER_SELF" "Self@12345"; SELF_TOKEN=$TOKEN
call "$SELF_TOKEN" GET /api/auth/me
[ "$(jget 'import json,sys;print(json.load(sys.stdin).get("dataScope",""))')" = self ] && ok "仅本人角色数据范围 self" || bad "self scope" "$BODY"
ADMIN_SID=$(sse_chat "$AT" "数据范围测试：管理员会话")
[ -n "$ADMIN_SID" ] && ok "管理员创建会话" || bad "管理员会话" "$(head -c 120 /tmp/sg-sse.txt)"
call "$SELF_TOKEN" GET "/api/sessions/$ADMIN_SID"; [ "$CODE" = 403 ] && ok "self 用户读取他人会话 403" || bad "跨用户读取" "$CODE"
check "self 用户重命名他人会话 403" "$SELF_TOKEN" PATCH "/api/sessions/$ADMIN_SID" 403 '{"title":"越权"}'
call "$SELF_TOKEN" GET /api/sessions
HAS_ADMIN=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));print('yes' if any(x['sessionId']=='$ADMIN_SID' for x in d) else 'no')")
[ "$HAS_ADMIN" = no ] && ok "self 会话列表不含他人会话" || bad "列表隔离" "出现他人会话"
SELF_SID=$(sse_chat "$SELF_TOKEN" "数据范围测试：本人会话")
[ -n "$SELF_SID" ] && ok "self 用户创建本人会话" || bad "self 会话" "$(head -c 120 /tmp/sg-sse.txt)"
call "$SELF_TOKEN" GET /api/sessions
HAS_SELF=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));print('yes' if any(x['sessionId']=='$SELF_SID' for x in d) else 'no')")
[ "$HAS_SELF" = yes ] && ok "self 会话列表含本人会话" || bad "本人会话列表" "$BODY"
call "$AT" GET /api/sessions
HAS_BOTH=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));ids={x['sessionId'] for x in d};print('yes' if {'$ADMIN_SID','$SELF_SID'} <= ids else 'no')")
[ "$HAS_BOTH" = yes ] && ok "all 管理员可见全部会话" || bad "all 列表" "缺少会话"

echo "== 6. 持久化失败锁定 =="
check "创建锁定测试用户" "$AT" POST /api/admin/users 200 "{\"username\":\"$TMPUSER_LOCK\",\"password\":\"Lock@12345\",\"roleIds\":[\"$SELF_ID\"],\"mustChangePassword\":false}"
LOCK_ID=$(jget 'import json,sys;print(json.load(sys.stdin)["user"]["id"])')
for i in 1 2 3 4; do call "" POST /api/auth/login "{\"username\":\"$TMPUSER_LOCK\",\"password\":\"wrong\"}"; done
call "" POST /api/auth/login "{\"username\":\"$TMPUSER_LOCK\",\"password\":\"wrong\"}"
[ "$CODE" = 429 ] && ok "第 5 次失败触发锁定 429" || bad "失败锁定" "$CODE $(head -c 160 /tmp/sg-body)"
call "" POST /api/auth/login "{\"username\":\"$TMPUSER_LOCK\",\"password\":\"Lock@12345\"}"
[ "$CODE" = 429 ] && ok "锁定期间正确密码仍被拒绝" || bad "锁定生效" "$CODE"
call "$AT" GET /api/admin/users
LOCKED=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));print('yes' if any(u['id']=='$LOCK_ID' and u.get('lockedOut') for u in d['users']) else 'no')")
[ "$LOCKED" = yes ] && ok "锁定状态持久化并可查询" || bad "锁定状态" "未标记 lockedOut"
check "管理员重置密码解锁" "$AT" POST "/api/admin/users/$LOCK_ID/reset-password" 200 '{"newPassword":"Unlock@98765"}'
login "$TMPUSER_LOCK" "Unlock@98765"
[ -n "$TOKEN" ] && ok "解锁后新密码可登录" || bad "解锁登录" "$BODY"

echo "== 7. 密码历史（禁止复用最近 3 次） =="
check "创建密码历史用户" "$AT" POST /api/admin/users 200 "{\"username\":\"$TMPUSER_HIST\",\"password\":\"Hist@12345\",\"roleIds\":[\"$SELF_ID\"],\"mustChangePassword\":false}"
login "$TMPUSER_HIST" "Hist@12345"; HIST_TOKEN=$TOKEN
check "第一次改密" "$HIST_TOKEN" POST /api/auth/change-password 200 '{"currentPassword":"Hist@12345","newPassword":"Hist@54321"}'
HIST_TOKEN=$(jget 'import json,sys;print(json.load(sys.stdin)["token"])')
check "复用最近密码被拒绝" "$HIST_TOKEN" POST /api/auth/change-password 400 '{"currentPassword":"Hist@54321","newPassword":"Hist@12345"}'
check "继续改为新密码" "$HIST_TOKEN" POST /api/auth/change-password 200 '{"currentPassword":"Hist@54321","newPassword":"Hist@98765"}'
HIST_TOKEN=$(jget 'import json,sys;print(json.load(sys.stdin)["token"])')

echo "== 8. 审计与普通用户越权 =="
check "管理员查询审计" "$AT" GET '/api/admin/audit?limit=300' 200
AUDIT_OK=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));acts={x['action'] for x in d['entries']};print('yes' if {'login.success','role.create','public'} <= acts or {'login.success','role.create'} <= acts else 'no')")
[ "$AUDIT_OK" = yes ] && ok "审计包含认证与权限事件" || bad "审计动作" "$(head -c 200 /tmp/sg-body)"
check "普通用户查询审计 403" "$CHILD_TOKEN" GET /api/admin/audit 403
check "普通用户创建角色 403" "$CHILD_TOKEN" POST /api/admin/roles 403 '{"name":"nope","menuCodes":[]}'

echo "== 9. 登出全部 =="
login "$TMPUSER_HIST" "Hist@98765"; H1=$TOKEN; HR1=$REFRESH
login "$TMPUSER_HIST" "Hist@98765"; H2=$TOKEN; HR2=$REFRESH
call "$H2" GET /api/auth/sessions
COUNT=$(python3 -c "import json;d=json.load(open('/tmp/sg-body'));print(len(d['sessions']))")
[ "$COUNT" -ge 2 ] && ok "存在多个登录会话（$COUNT）" || bad "多会话" "$BODY"
check "登出全部设备" "$H2" DELETE /api/auth/sessions 200
REVOKED=$(jget 'import json,sys;print(json.load(sys.stdin).get("revoked",0))')
[ "$REVOKED" -ge 2 ] && ok "登出全部撤销 $REVOKED 个会话" || bad "撤销数量" "$REVOKED"
call "$H2" GET /api/auth/me; [ "$CODE" = 401 ] && ok "登出全部后访问令牌失效" || bad "全部登出令牌" "$CODE"
call "" POST /api/auth/refresh "{\"refreshToken\":\"$HR2\"}"; [ "$CODE" = 401 ] && ok "登出全部后刷新令牌失效" || bad "全部登出刷新" "$CODE"

# 清理测试会话（保留审计与账号，便于人工复查）
call "$AT" DELETE "/api/sessions/$ADMIN_SID" >/dev/null 2>&1 || true
call "$AT" DELETE "/api/sessions/$SELF_SID" >/dev/null 2>&1 || true

echo; echo "结果：$PASS 通过 / $FAIL 失败"; [ "$FAIL" -eq 0 ] || exit 1
