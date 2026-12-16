#!/usr/bin/env bash
# RBAC 菜单/按钮/API 矩阵测试（第二轮）。
# 用法： BASE=http://localhost:5170 ./scripts/audit/rbac-menu-matrix.sh
# 依赖： curl、python3。首次运行需要 admin 初始密码 Admin@12345；脚本会自动改密为 Admin@123456。
set -u

BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASSWORD=${ADMIN_PASSWORD:-Admin@123456}
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
PASS=0
FAIL=0

say() { printf '%s\n' "$*"; }
ok() { PASS=$((PASS + 1)); say "  ✓ $*"; }
bad() { FAIL=$((FAIL + 1)); say "  ✗ $*"; }

login() { # login <user> <password> [--bootstrap]
  local user=$1 password=$2 bootstrap=${3:-}
  local code
  code=$(curl -s -o "$TMP/login.json" -w '%{http_code}' -X POST "$BASE/api/auth/login" \
    -H 'Content-Type: application/json' -d "{\"username\":\"$user\",\"password\":\"$password\"}")
  if [ "$code" = "200" ]; then
    python3 - "$TMP/login.json" <<'PY'
import json,sys
d=json.load(open(sys.argv[1]))
print(d.get('token',''))
PY
    return 0
  fi
  if [ -n "$bootstrap" ] && [ "$user" = "$ADMIN_USER" ] && [ "$password" = "Admin@123456" ]; then
    # 回退到初始密码，并在强制改密后切换到 Admin@123456。
    local token
    token=$(login "$user" "Admin@12345")
    [ -z "$token" ] && return 1
    code=$(curl -s -o "$TMP/cp.json" -w '%{http_code}' -X POST "$BASE/api/auth/change-password" \
      -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
      -d '{"currentPassword":"Admin@12345","newPassword":"Admin@123456"}')
    [ "$code" = "200" ] || return 1
    python3 - "$TMP/cp.json" <<'PY'
import json,sys
print(json.load(open(sys.argv[1])).get('token',''))
PY
    return 0
  fi
  return 1
}

call() { # call <token> <method> <path> [body]
  local token=$1 method=$2 path=$3 body=${4:-}
  local args=(-s -o "$TMP/body.json" -w '%{http_code}' -X "$method" -H "Authorization: Bearer $token")
  if [ -n "$body" ]; then
    args+=(-H 'Content-Type: application/json' -d "$body")
  fi
  curl "${args[@]}" "$BASE$path"
}

row() { # row <label> <method> <path> <body> <expect-admin> <expect-operator> <expect-viewer> <expect-custom>
  local label=$1 method=$2 path=$3 body=$4
  local exp_admin=$5 exp_operator=$6 exp_viewer=$7 exp_custom=$8
  local -a tokens=("$ADMIN_TOKEN" "$OPERATOR_TOKEN" "$VIEWER_TOKEN" "$CUSTOM_TOKEN")
  local -a names=("admin" "operator" "viewer" "custom")
  local -a expected=("$exp_admin" "$exp_operator" "$exp_viewer" "$exp_custom")
  local results=()
  local index=0 line_ok=1
  for token in "${tokens[@]}"; do
    local status actual
    status=$(call "$token" "$method" "$path" "$body")
    if [ "$status" = "403" ]; then actual="DENY"; else actual="ALLOW"; fi
    results+=("${names[$index]}=$actual($status)")
    if [ "$actual" != "${expected[$index]}" ]; then line_ok=0; fi
    index=$((index + 1))
  done
  if [ "$line_ok" = "1" ]; then
    ok "$method $path  ${results[*]}"
  else
    bad "$method $path  ${results[*]}  期望: ${expected[*]}"
  fi
}

say "== 0. 登录与强制改密 =="
ADMIN_TOKEN=$(login "$ADMIN_USER" "$ADMIN_PASSWORD" --bootstrap) || { bad "admin 登录失败"; exit 1; }
ok "admin 登录成功"

FORCED_TOKEN=$(login "$ADMIN_USER" "Admin@12345")
if [ -n "$FORCED_TOKEN" ]; then
  FORCED=$(curl -s -o "$TMP/forced.json" -w '%{http_code}' -H "Authorization: Bearer $FORCED_TOKEN" "$BASE/api/admin/menus")
  say "  · 初始密码令牌访问业务接口：HTTP $FORCED（应为 403 password_change_required）"
else
  say "  · admin 已是改密后状态，跳过强制改密探测"
fi

MENUS_CODE=$(call "$ADMIN_TOKEN" GET /api/admin/menus)
COUNTS=$(python3 - "$TMP/body.json" 2>/dev/null <<'PY'
import json,sys
try:
  d=json.load(open(sys.argv[1]));print(d['counts'])
except Exception: print('n/a')
PY
)
[ "$MENUS_CODE" = "200" ] && ok "菜单树下发：$COUNTS" || bad "菜单树获取失败 HTTP $MENUS_CODE"

say "== 1. 准备角色与测试账号 =="
call "$ADMIN_TOKEN" GET /api/admin/roles >/dev/null
python3 - "$TMP/body.json" > "$TMP/roleids.txt" <<'PY'
import json,sys
roles={r['name']:r['id'] for r in json.load(open(sys.argv[1]))['roles']}
print(roles.get('operator',''))
print(roles.get('viewer',''))
print(roles.get('auditor',''))
PY
mapfile -t ROLE_IDS < "$TMP/roleids.txt"
OPERATOR_ROLE=${ROLE_IDS[0]}
VIEWER_ROLE=${ROLE_IDS[1]}
CUSTOM_ROLE=${ROLE_IDS[2]}

if [ -z "${CUSTOM_ROLE:-}" ]; then
  code=$(call "$ADMIN_TOKEN" POST /api/admin/roles '{"name":"auditor","displayName":"审计员","description":"仅对话与删除智能体","menuCodes":["chat","chat.use","agents.delete"]}')
  call "$ADMIN_TOKEN" GET /api/admin/roles >/dev/null
  CUSTOM_ROLE=$(python3 - "$TMP/body.json" <<'PY'
import json,sys
print(next((r['id'] for r in json.load(open(sys.argv[1]))['roles'] if r['name']=='auditor'),''))
PY
)
  say "  · 创建自定义角色 auditor（HTTP $code）"
fi

call "$ADMIN_TOKEN" GET /api/admin/users >/dev/null
python3 - "$TMP/body.json" > "$TMP/userids.txt" <<'PY'
import json,sys
users={u['username']:u['id'] for u in json.load(open(sys.argv[1]))['users']}
print(users.get('operator1',''))
print(users.get('viewer1',''))
print(users.get('auditor1',''))
PY
mapfile -t USER_IDS < "$TMP/userids.txt"

create_user() { # create_user <username> <display> <password> <roleId>
  local name=$1 display=$2 password=$3 role=$4
  local code
  code=$(call "$ADMIN_TOKEN" POST /api/admin/users \
    "{\"username\":\"$name\",\"displayName\":\"$display\",\"password\":\"$password\",\"roleIds\":[\"$role\"],\"mustChangePassword\":false}")
  [ "$code" = "200" ] && say "  · 创建用户 $name" || say "  · 用户 $name 已存在（HTTP $code）"
}

[ -z "${USER_IDS[0]:-}" ] && create_user operator1 "运维甲" "Operator@12345" "$OPERATOR_ROLE"
[ -z "${USER_IDS[1]:-}" ] && create_user viewer1 "观察乙" "Viewer@12345" "$VIEWER_ROLE"
[ -z "${USER_IDS[2]:-}" ] && create_user auditor1 "审计丙" "Auditor@12345" "$CUSTOM_ROLE"

OPERATOR_TOKEN=$(login operator1 'Operator@12345') || { bad "operator1 登录失败"; exit 1; }
VIEWER_TOKEN=$(login viewer1 'Viewer@12345') || { bad "viewer1 登录失败"; exit 1; }
CUSTOM_TOKEN=$(login auditor1 'Auditor@12345') || { bad "auditor1 登录失败"; exit 1; }
ok "operator / viewer / custom 均可登录"

say "== 2. 菜单下发检查 =="
for entry in "operator:$OPERATOR_TOKEN" "viewer:$VIEWER_TOKEN" "custom:$CUSTOM_TOKEN"; do
  name=${entry%%:*}
  token=${entry#*:}
  call "$token" GET /api/auth/me >/dev/null
  python3 - "$TMP/body.json" "$name" <<'PY'
import json,sys
d=json.load(open(sys.argv[1])); name=sys.argv[2]
tree=d.get('menuTree') or []
tops=[n['code'] for n in tree]

def pages(nodes):
    for n in nodes:
        if n['type']=='page': yield n['code']
        yield from pages(n.get('children') or [])

print(f"  · {name}: 顶级菜单={tops} 页面={sorted(set(pages(tree)))} 权限码={len(d.get('permissions') or [])}")
PY
done

say "== 3. 权限矩阵（ALLOW=非 403，DENY=403） =="
row "菜单树" GET /api/admin/menus '' ALLOW DENY DENY DENY
row "新增菜单" POST /api/admin/menus '{"code":"x"}' ALLOW DENY DENY DENY
row "编辑菜单" PUT /api/admin/menus/chat '{}' ALLOW DENY DENY DENY
row "删除菜单" DELETE /api/admin/menus/not-exists '' ALLOW DENY DENY DENY
row "角色列表" GET /api/admin/roles '' ALLOW DENY DENY DENY
row "角色启停" POST "/api/admin/roles/$OPERATOR_ROLE/toggle" '{"enabled":true}' ALLOW DENY DENY DENY
row "用户列表" GET /api/admin/users '' ALLOW DENY DENY DENY
row "有效权限" GET "/api/admin/users/${USER_IDS[0]}/effective" '' ALLOW DENY DENY DENY
row "用户级授权" PUT "/api/admin/users/${USER_IDS[0]}/grants" '{"allow":[],"deny":[]}' ALLOW DENY DENY DENY
row "智能体列表" GET /api/admin/agents '' ALLOW ALLOW ALLOW ALLOW
row "新增智能体" POST /api/admin/agents '{}' ALLOW ALLOW DENY DENY
row "启停智能体" POST /api/admin/agents/none/toggle '{"enabled":false}' ALLOW ALLOW DENY DENY
row "模型列表" GET /api/admin/models '' ALLOW ALLOW ALLOW DENY
row "新增模型" POST /api/admin/models '{}' ALLOW ALLOW DENY DENY
row "工具列表" GET /api/admin/tools '' ALLOW ALLOW ALLOW DENY
row "MCP 列表" GET /api/admin/mcp-servers '' ALLOW ALLOW ALLOW DENY
row "技能列表" GET /api/admin/skills '' ALLOW ALLOW ALLOW DENY
row "导入技能" POST /api/admin/skills/import/git '{"url":""}' ALLOW ALLOW DENY DENY
row "技能文件树" GET /api/skills/pdf/tree '' ALLOW ALLOW ALLOW DENY
row "数据库诊断" GET /api/admin/database '' ALLOW DENY DENY DENY
row "事务自检" POST /api/admin/database/transaction-probe '' ALLOW DENY DENY DENY
row "重载配置" POST /api/admin/reload '{}' ALLOW DENY DENY DENY
row "配置快照" GET /api/config '' ALLOW ALLOW ALLOW ALLOW
row "运行元数据" GET /api/meta '' ALLOW ALLOW ALLOW ALLOW
row "会话列表" GET /api/sessions '' ALLOW ALLOW ALLOW ALLOW
row "审批模式" POST /api/approval-mode '{"mode":"readonly"}' ALLOW ALLOW DENY DENY
row "插件信息" GET /api/admin/plugins '' ALLOW ALLOW ALLOW ALLOW

say ""
say "结果：$PASS 通过 / $FAIL 失败"
[ "$FAIL" = "0" ]
