#!/usr/bin/env bash
# 第一轮：菜单管理（CRUD / 排序 / 显隐 / 启停 / 删除保护）+ 动态授权与路由数据。
# 用法： BASE=http://localhost:5170 ADMIN_PASSWORD=Admin@123456 ./scripts/audit/menu-admin-test.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASSWORD=${ADMIN_PASSWORD:-Admin@123456}
SUFFIX=${SUFFIX:-$RANDOM}
PASS=0; FAIL=0
TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT

ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: ${2:-}"; }
login(){
  curl -s -X POST "$BASE/api/auth/login" -H 'Content-Type: application/json' \
    -d "{\"username\":\"$1\",\"password\":\"$2\"}" \
    | python3 -c "import json,sys;d=json.load(sys.stdin);print(d.get('token',''))"
}
call(){
  local token=$1 method=$2 path=$3 data=${4-}
  local args=(-sS -m 30 -o "$TMP/body" -w '%{http_code}' -X "$method" -H "Authorization: Bearer $token")
  [ -n "$data" ] && args+=(-H 'Content-Type: application/json' -d "$data")
  CODE=$(curl "${args[@]}" "$BASE$path")
}
check(){
  local name=$1 token=$2 method=$3 path=$4 expect=$5 data=${6-}
  call "$token" "$method" "$path" "$data"
  if [ "$CODE" = "$expect" ]; then ok "$name"; else bad "$name" "期望 $expect 实际 $CODE $(head -c 200 "$TMP/body")"; fi
}
jget(){ python3 -c "$1" < "$TMP/body"; }

echo "== 0. 登录 =="
ADMIN_TOKEN=$(login "$ADMIN_USER" "$ADMIN_PASSWORD")
[ -n "$ADMIN_TOKEN" ] || { echo "admin 登录失败（$ADMIN_PASSWORD），请先运行 scripts/audit/auth-flow.sh 或确认密码。"; exit 1; }
ok "admin 登录成功"

PAGE="custom.lab$SUFFIX"
BTN="custom.labbtn$SUFFIX"
PAGE2="custom.lab2$SUFFIX"
ROLE="labrole$SUFFIX"
USER="labuser$SUFFIX"
ROUTE="/custom/lab$SUFFIX"
ROUTE2="/custom/lab2$SUFFIX"

echo "== 1. 菜单 CRUD 与校验 =="
check "新增自定义页面" "$ADMIN_TOKEN" POST /api/admin/menus 200 \
  "{\"code\":\"$PAGE\",\"name\":\"实验室页面\",\"type\":\"page\",\"route\":\"$ROUTE\",\"component\":\"config\",\"icon\":\"DataAnalysis\",\"sort\":80,\"description\":\"菜单管理测试\",\"visible\":true,\"enabled\":true}"
check "新增第二个页面（用于排序）" "$ADMIN_TOKEN" POST /api/admin/menus 200 \
  "{\"code\":\"$PAGE2\",\"name\":\"实验室页面二\",\"type\":\"page\",\"route\":\"$ROUTE2\",\"component\":\"config\",\"sort\":81}"
check "重复权限码 409" "$ADMIN_TOKEN" POST /api/admin/menus 409 \
  "{\"code\":\"$PAGE\",\"name\":\"重复\",\"type\":\"page\",\"route\":\"/custom/dup\",\"component\":\"config\"}"
check "非法权限码 400" "$ADMIN_TOKEN" POST /api/admin/menus 400 \
  "{\"code\":\"Bad Code!\",\"name\":\"非法\",\"type\":\"page\",\"route\":\"/custom/bad\",\"component\":\"config\"}"
check "按钮挂目录下 400" "$ADMIN_TOKEN" POST /api/admin/menus 400 \
  "{\"code\":\"badbtn$SUFFIX\",\"name\":\"坏按钮\",\"type\":\"button\",\"parentCode\":\"system\"}"
check "按钮缺父页面 400" "$ADMIN_TOKEN" POST /api/admin/menus 400 \
  "{\"code\":\"badbtn2$SUFFIX\",\"name\":\"坏按钮2\",\"type\":\"button\"}"
check "页面缺路由 400" "$ADMIN_TOKEN" POST /api/admin/menus 400 \
  "{\"code\":\"badpage$SUFFIX\",\"name\":\"坏页面\",\"type\":\"page\",\"component\":\"config\"}"
check "未知组件 400" "$ADMIN_TOKEN" POST /api/admin/menus 400 \
  "{\"code\":\"badpage2$SUFFIX\",\"name\":\"坏页面2\",\"type\":\"page\",\"route\":\"/custom/bad2\",\"component\":\"unknown\"}"
check "新增按钮" "$ADMIN_TOKEN" POST /api/admin/menus 200 \
  "{\"code\":\"$BTN\",\"name\":\"实验室操作\",\"type\":\"button\",\"parentCode\":\"$PAGE\",\"sort\":1}"

call "$ADMIN_TOKEN" GET /api/admin/menus
FLAT_OK=$(jget "import json,sys;d=json.load(sys.stdin);m=[x for x in d['flat'] if x['code']=='$PAGE'];print('1' if m and m[0]['isSystem']==False and m[0]['route']=='$ROUTE' else '0')")
[ "$FLAT_OK" = "1" ] && ok "菜单列表返回新页面（isSystem=false、route 正确）" || bad "菜单列表" "未找到 $PAGE"

echo "== 2. 排序 / 显示 / 禁用 =="
check "调整排序到 5（上移）" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 200 '{"sort":5}'
call "$ADMIN_TOKEN" GET /api/admin/menus
ORDER=$(jget "import json,sys;d=json.load(sys.stdin);codes=[x['code'] for x in d['flat']];print('1' if codes.index('$PAGE') < codes.index('$PAGE2') else '0')")
[ "$ORDER" = "1" ] && ok "排序字段影响菜单顺序（$PAGE 在 $PAGE2 之前）" || bad "排序" "顺序未变"

check "隐藏菜单" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 200 '{"visible":false}'
call "$ADMIN_TOKEN" GET /api/admin/menus
HIDDEN=$(jget "import json,sys;d=json.load(sys.stdin);m=[x for x in d['flat'] if x['code']=='$PAGE'];print('1' if m and m[0]['visible']==False else '0')")
[ "$HIDDEN" = "1" ] && ok "隐藏标记已保存" || bad "隐藏菜单" "visible 未更新"
check "恢复显示" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 200 '{"visible":true}'

check "修改路由（动态路由数据）" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 200 "{\"route\":\"$ROUTE-v2\"}"
check "恢复路由" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 200 "{\"route\":\"$ROUTE\"}"
check "类型不可修改 400" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 400 '{"type":"directory"}'

echo "== 3. 角色 / 用户授权联动 =="
check "创建角色并授予自定义页面+按钮" "$ADMIN_TOKEN" POST /api/admin/roles 200 \
  "{\"name\":\"$ROLE\",\"displayName\":\"实验室角色\",\"description\":\"菜单测试\",\"menuCodes\":[\"$PAGE\",\"$BTN\"]}"
ROLE_ID=$(jget "import json,sys;print(json.load(sys.stdin)['id'])")
[ -n "$ROLE_ID" ] && ok "角色创建成功" || bad "角色创建" "无 id"

check "创建用户并分配角色" "$ADMIN_TOKEN" POST /api/admin/users 200 \
  "{\"username\":\"$USER\",\"displayName\":\"实验室用户\",\"password\":\"MenuLab@12345\",\"roleIds\":[\"$ROLE_ID\"],\"mustChangePassword\":false}"
USER_ID=$(jget "import json,sys;print(json.load(sys.stdin)['user']['id'])")
USER_TOKEN=$(login "$USER" 'MenuLab@12345')
[ -n "$USER_TOKEN" ] && ok "测试用户登录成功" || bad "测试用户登录" "无令牌"

call "$USER_TOKEN" GET /api/auth/me
LINK=$(python3 -c "import json,sys;d=json.load(open('$TMP/body'));p=d.get('permissions') or [];nodes=[n for n in d.get('menuTree') or [] if n['code']=='$PAGE'];print('1' if '$PAGE' in p and '$BTN' in p and nodes and nodes[0]['route']=='$ROUTE' and nodes[0]['component']=='config' else '0')")
[ "$LINK" = "1" ] && ok "角色授权 → 菜单树携带 route/component，可直接生成前端路由" || bad "授权联动" "权限或路由数据缺失"

check "用户级 allow 追加 chat.use" "$ADMIN_TOKEN" PUT "/api/admin/users/$USER_ID/grants" 200 '{"allow":["chat.use"],"deny":[]}'
call "$USER_TOKEN" GET /api/auth/me
GRANTED=$(jget "import json,sys;d=json.load(sys.stdin);p=d.get('permissions') or [];print('1' if 'chat.use' in p and 'chat' in p and '$PAGE' in p else '0')")
[ "$GRANTED" = "1" ] && ok "用户级 allow 生效（自动补齐 chat 祖先）" || bad "用户级 allow" "未生效"

check "用户级 deny 优先于角色" "$ADMIN_TOKEN" PUT "/api/admin/users/$USER_ID/grants" 200 '{"allow":["chat.use"],"deny":["chat.use"]}'
call "$USER_TOKEN" GET /api/auth/me
DENIED=$(jget "import json,sys;d=json.load(sys.stdin);p=d.get('permissions') or [];print('1' if 'chat.use' not in p and '$PAGE' in p else '0')")
[ "$DENIED" = "1" ] && ok "deny > allow（chat.use 被排除，角色权限保留）" || bad "deny 优先级" "未生效"
check "清空用户级授权" "$ADMIN_TOKEN" PUT "/api/admin/users/$USER_ID/grants" 200 '{"allow":[],"deny":[]}'

check "禁用角色" "$ADMIN_TOKEN" POST "/api/admin/roles/$ROLE_ID/toggle" 200 '{"enabled":false}'
call "$USER_TOKEN" GET /api/auth/me
ROLE_OFF=$(jget "import json,sys;d=json.load(sys.stdin);print('1' if '$PAGE' not in (d.get('permissions') or []) else '0')")
[ "$ROLE_OFF" = "1" ] && ok "禁用角色后权限立即失效（同一令牌）" || bad "禁用角色" "权限仍存在"
check "启用角色" "$ADMIN_TOKEN" POST "/api/admin/roles/$ROLE_ID/toggle" 200 '{"enabled":true}'
call "$USER_TOKEN" GET /api/auth/me
ROLE_ON=$(jget "import json,sys;d=json.load(sys.stdin);print('1' if '$PAGE' in (d.get('permissions') or []) else '0')")
[ "$ROLE_ON" = "1" ] && ok "重新启用角色后权限恢复" || bad "启用角色" "权限未恢复"

call "$ADMIN_TOKEN" GET /api/admin/roles
ADMIN_ROLE_ID=$(jget "import json,sys;d=json.load(sys.stdin);print([r['id'] for r in d['roles'] if r['name']=='admin'][0])")
check "admin 角色禁止禁用 409" "$ADMIN_TOKEN" POST "/api/admin/roles/$ADMIN_ROLE_ID/toggle" 409 '{"enabled":false}'

echo "== 4. 菜单启停与删除保护 =="
check "禁用菜单" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 200 '{"enabled":false}'
call "$USER_TOKEN" GET /api/auth/me
MENU_OFF=$(jget "import json,sys;d=json.load(sys.stdin);print('1' if '$PAGE' not in (d.get('permissions') or []) else '0')")
[ "$MENU_OFF" = "1" ] && ok "禁用菜单后其权限立即失效（含子孙）" || bad "禁用菜单" "权限仍存在"
check "启用菜单" "$ADMIN_TOKEN" PUT "/api/admin/menus/$PAGE" 200 '{"enabled":true}'

check "系统菜单禁止删除 409" "$ADMIN_TOKEN" DELETE /api/admin/menus/chat 409
check "有子节点的菜单禁止删除 409" "$ADMIN_TOKEN" DELETE "/api/admin/menus/$PAGE" 409
check "被角色引用的按钮禁止删除 409" "$ADMIN_TOKEN" DELETE "/api/admin/menus/$BTN" 409

echo "== 5. 清理 =="
check "解除用户角色" "$ADMIN_TOKEN" PUT "/api/admin/users/$USER_ID" 200 '{"roleIds":[]}'
check "删除角色" "$ADMIN_TOKEN" DELETE "/api/admin/roles/$ROLE_ID" 200
check "删除按钮" "$ADMIN_TOKEN" DELETE "/api/admin/menus/$BTN" 200
check "删除页面" "$ADMIN_TOKEN" DELETE "/api/admin/menus/$PAGE" 200
check "删除第二个页面" "$ADMIN_TOKEN" DELETE "/api/admin/menus/$PAGE2" 200

echo
echo "结果：$PASS 通过 / $FAIL 失败"
[ "$FAIL" -eq 0 ] || exit 1
