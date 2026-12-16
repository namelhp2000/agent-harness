#!/usr/bin/env bash
# 配置中心操作级 RBAC 矩阵（第二轮）：菜单下发、页签读取、每个写/导入/启停/默认/重载操作。
# 用法： BASE=http://localhost:5170 ./scripts/audit/config-matrix-test.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
ADMIN_INITIAL=${ADMIN_INITIAL:-Admin@12345}
ADMIN_PASSWORD=${ADMIN_PASSWORD:-Admin@123456}
PASS=0; FAIL=0; FAILED=()
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); FAILED+=("$1 :: $2"); echo "  FAIL  $1 :: $2"; }

call(){ local token=$1 method=$2 path=$3 data=${4-}
  local args=(-sS -m 90 -o /tmp/cm-body -w '%{http_code}' -X "$method" "$BASE$path")
  [ -n "$token" ] && args+=(-H "Authorization: Bearer $token")
  [ -n "$data" ] && args+=(-H 'Content-Type: application/json' -d "$data")
  CODE=$(curl "${args[@]}"); BODY=$(cat /tmp/cm-body)
}
expect(){ call "${2}" "${3}" "${4}" "${6-}"
  if [ "$CODE" = "$5" ]; then ok "$1 (HTTP $5)"; else bad "$1" "期望 $5 实际 $CODE：$(head -c 220 /tmp/cm-body)"; fi
}
expect_not403(){ call "${2}" "${3}" "${4}" "${6-}"
  if [ "$CODE" != "403" ]; then ok "$1 (HTTP $CODE)"; else bad "$1" "不应 403：$(head -c 200 /tmp/cm-body)"; fi
}
expect_upload(){ local token=$1 path=$2 file=$3 expected=$4 name=$5
  CODE=$(curl -sS -m 60 -o /tmp/cm-body -w '%{http_code}' -X POST -H "Authorization: Bearer $token" -F "file=@$file" "$BASE$path")
  BODY=$(cat /tmp/cm-body)
  if [ "$CODE" = "$expected" ]; then ok "$name (HTTP $expected)"; else bad "$name" "期望 $expected 实际 $CODE：$(head -c 200 /tmp/cm-body)"; fi
}
pyget(){ python3 -c "$1" < /tmp/cm-body 2>/dev/null; }
login_token(){ call "" POST /api/auth/login "{\"username\":\"$1\",\"password\":\"$2\"}"; [ "$CODE" = "200" ] && pyget 'import json,sys; print(json.load(sys.stdin)["token"])'; }
role_id(){ call "$1" GET /api/admin/roles; python3 -c "import json,sys;d=json.load(sys.stdin);print(next((r['id'] for r in d['roles'] if r['name']=='$2'),''))" < /tmp/cm-body; }
user_exists(){ call "$1" GET /api/admin/users; python3 -c "import json,sys;print('yes' if any(u['username']=='$2' for u in json.load(sys.stdin)['users']) else '')" < /tmp/cm-body; }
pages_of(){ call "$1" GET /api/auth/me; python3 -c "
import json,sys
d=json.load(sys.stdin); out=[]
def walk(nodes):
    for n in nodes:
        if n['type']=='page': out.append(n['code'])
        walk(n.get('children') or [])
walk(d.get('menuTree') or [])
print(','.join(sorted(set(out))))" < /tmp/cm-body; }

echo "== 0. 准备账号与角色 =="
ADMIN_TOKEN=$(login_token admin "$ADMIN_PASSWORD")
if [ -z "$ADMIN_TOKEN" ]; then
  ADMIN_TOKEN=$(login_token admin "$ADMIN_INITIAL")
  call "$ADMIN_TOKEN" POST /api/auth/change-password "{\"currentPassword\":\"$ADMIN_INITIAL\",\"newPassword\":\"$ADMIN_PASSWORD\"}"
  ADMIN_TOKEN=$(pyget 'import json,sys; print(json.load(sys.stdin).get("token",""))')
fi
[ -n "$ADMIN_TOKEN" ] && ok "admin 登录并完成强制改密" || { bad "admin 准备" "无令牌"; exit 1; }

CONFIG_RO=$(role_id "$ADMIN_TOKEN" config_ro)
if [ -z "$CONFIG_RO" ]; then
  expect "创建 config_ro 角色（配置只读）" "$ADMIN_TOKEN" POST /api/admin/roles 200 \
    '{"name":"config_ro","displayName":"配置只读","description":"仅配置页面与查看","menuCodes":["config.agents","config.models","config.tools","config.mcp","config.skills","agents.view","models.view","tools.view","mcp.view","skills.view","skills.browse"]}'
  CONFIG_RO=$(pyget 'import json,sys; print(json.load(sys.stdin)["id"])')
fi
CHAT_ONLY=$(role_id "$ADMIN_TOKEN" chat_only)
if [ -z "$CHAT_ONLY" ]; then
  expect "创建 chat_only 角色（仅对话）" "$ADMIN_TOKEN" POST /api/admin/roles 200 \
    '{"name":"chat_only","displayName":"仅对话","menuCodes":["chat","chat.use"]}'
  CHAT_ONLY=$(pyget 'import json,sys; print(json.load(sys.stdin)["id"])')
fi
VIEWER_ROLE=$(role_id "$ADMIN_TOKEN" viewer)
OPERATOR_ROLE=$(role_id "$ADMIN_TOKEN" operator)
[ -n "$VIEWER_ROLE" ] && [ -n "$OPERATOR_ROLE" ] || { bad "内置角色" "缺少 operator/viewer"; exit 1; }

for spec in "operator1:Operator@12345:$OPERATOR_ROLE" "viewer1:Viewer@12345:$VIEWER_ROLE" "configro1:Config@12345:$CONFIG_RO" "chaton1:Chat@12345:$CHAT_ONLY"; do
  user=${spec%%:*}; rest=${spec#*:}; pass=${rest%%:*}; role=${rest#*:}
  if [ -n "$(user_exists "$ADMIN_TOKEN" "$user")" ]; then
    ok "用户 $user 已存在"
  else
    expect "创建用户 $user" "$ADMIN_TOKEN" POST /api/admin/users 200 \
      "{\"username\":\"$user\",\"displayName\":\"$user\",\"password\":\"$pass\",\"roleIds\":[\"$role\"],\"mustChangePassword\":false}"
  fi
done
OPERATOR_TOKEN=$(login_token operator1 'Operator@12345')
VIEWER_TOKEN=$(login_token viewer1 'Viewer@12345')
CONFIGRO_TOKEN=$(login_token configro1 'Config@12345')
CHATON_TOKEN=$(login_token chaton1 'Chat@12345')
for pair in "operator1:$OPERATOR_TOKEN" "viewer1:$VIEWER_TOKEN" "configro1:$CONFIGRO_TOKEN" "chaton1:$CHATON_TOKEN"; do
  [ -n "${pair#*:}" ] && ok "${pair%%:*} 登录" || bad "${pair%%:*} 登录" "无令牌"
done

echo "== 1. 菜单下发（后端菜单树决定页面集合） =="
check_pages(){ local name=$1 token=$2 expected=$3
  local actual; actual=$(pages_of "$token")
  if [ "$actual" = "$expected" ]; then ok "$name 页面集合"; else bad "$name 页面集合" "期望 [$expected] 实际 [$actual]"; fi
}
check_pages admin "$ADMIN_TOKEN" "chat,config.agents,config.mcp,config.models,config.skills,config.tools,profile,system.logs,system.maintenance,system.menus,system.roles,system.users"
check_pages operator "$OPERATOR_TOKEN" "chat,config.agents,config.mcp,config.models,config.skills,config.tools,profile"
check_pages viewer "$VIEWER_TOKEN" "chat,config.agents,config.mcp,config.models,config.skills,config.tools,profile"
check_pages config_ro "$CONFIGRO_TOKEN" "config.agents,config.mcp,config.models,config.skills,config.tools"
check_pages chat_only "$CHATON_TOKEN" "chat"

echo "== 2. 各页签读取权限 =="
for reader in "admin:$ADMIN_TOKEN" "operator:$OPERATOR_TOKEN" "viewer:$VIEWER_TOKEN" "config_ro:$CONFIGRO_TOKEN"; do
  name=${reader%%:*}; token=${reader#*:}
  for pair in "agents:/api/admin/agents" "models:/api/admin/models" "tools:/api/admin/tools" "mcp:/api/admin/mcp-servers" "skills:/api/admin/skills" "plugins:/api/admin/plugins" "config:/api/config"; do
    label=${pair%%:*}; path=${pair#*:}
    expect "$name 读取 $label" "$token" GET "$path" 200
  done
done
expect "chat_only 禁止读取智能体列表" "$CHATON_TOKEN" GET /api/admin/agents 403
expect "chat_only 禁止读取模型列表" "$CHATON_TOKEN" GET /api/admin/models 403
expect "chat_only 禁止读取配置快照" "$CHATON_TOKEN" GET /api/config 403
expect "config_ro 禁止读取数据库诊断" "$CONFIGRO_TOKEN" GET /api/admin/database 403
expect "admin 读取数据库诊断" "$ADMIN_TOKEN" GET /api/admin/database 200
expect "operator 浏览技能文件树" "$OPERATOR_TOKEN" GET /api/skills/workspace-inspector/tree 200
expect "viewer 浏览技能文件树" "$VIEWER_TOKEN" GET /api/skills/workspace-inspector/tree 200
expect "config_ro 浏览技能文件树" "$CONFIGRO_TOKEN" GET /api/skills/workspace-inspector/tree 200
expect "chat_only 禁止浏览技能文件树" "$CHATON_TOKEN" GET /api/skills/workspace-inspector/tree 403

echo "== 3. 只读角色：全部写操作 403 =="
printf 'not a zip' > /tmp/not-a-skill.zip
for reader in "viewer:$VIEWER_TOKEN" "config_ro:$CONFIGRO_TOKEN" "chat_only:$CHATON_TOKEN"; do
  name=${reader%%:*}; token=${reader#*:}
  expect "$name 新增智能体 403" "$token" POST /api/admin/agents 403 '{"id":"audit-agent","name":"审计智能体","model":"default"}'
  expect "$name 编辑智能体 403" "$token" PUT /api/admin/agents/default 403 '{"description":"x"}'
  expect "$name 删除智能体 403" "$token" DELETE /api/admin/agents/default 403
  expect "$name 设默认智能体 403" "$token" POST /api/admin/agents/default/default 403
  expect "$name 启停智能体 403" "$token" POST /api/admin/agents/default/toggle 403 '{"enabled":false}'
  expect "$name 新增模型 403" "$token" POST /api/admin/models 403 '{"name":"audit-model","provider":"mock","model":"m"}'
  expect "$name 编辑模型 403" "$token" PUT /api/admin/models/default 403 '{"description":"x"}'
  expect "$name 删除模型 403" "$token" DELETE /api/admin/models/default 403
  expect "$name 启停模型 403" "$token" POST /api/admin/models/default/toggle 403 '{"enabled":false}'
  expect "$name 启停工具 403" "$token" POST /api/admin/tools/now/toggle 403 '{"enabled":false}'
  expect "$name 新增 MCP 403" "$token" POST /api/admin/mcp-servers 403 '{"name":"audit-mcp","transport":"http","url":"http://127.0.0.1:9/mcp"}'
  expect "$name 编辑 MCP 403" "$token" PUT /api/admin/mcp-servers/demo 403 '{"timeoutSeconds":60}'
  expect "$name 删除 MCP 403" "$token" DELETE /api/admin/mcp-servers/demo 403
  expect "$name 启停 MCP 403" "$token" POST /api/admin/mcp-servers/demo/toggle 403 '{"enabled":false}'
  expect "$name 新增技能 403" "$token" POST /api/admin/skills 403 '{"name":"audit-inline","kind":"inline","body":"# x"}'
  expect "$name 编辑技能 403" "$token" PUT /api/admin/skills/answer-format 403 '{"description":"x"}'
  expect "$name 删除技能 403" "$token" DELETE /api/admin/skills/answer-format 403
  expect "$name 启停技能 403" "$token" POST /api/admin/skills/toggle/answer-format 403 '{"enabled":false}'
  expect_upload "$token" /api/admin/skills/import/zip /tmp/not-a-skill.zip 403 "$name 导入技能 403"
  expect "$name 导入 Git 技能 403" "$token" POST /api/admin/skills/import/git 403 '{"url":"https://github.com/example/skills"}'
  expect "$name 切换审批模式 403" "$token" POST /api/approval-mode 403 '{"mode":"all"}'
  expect "$name 新增审批规则 403" "$token" POST /api/approval-rules 403 '{"tool":"write_file","decision":"allow"}'
  expect "$name 重载配置 403" "$token" POST /api/admin/reload 403 '{}'
  expect "$name 事务探针 403" "$token" POST /api/admin/database/transaction-probe 403 '{}'
  expect "$name 重新导入配置 403" "$token" POST /api/admin/database/reseed 403 '{}'
  expect "$name 新增用户 403" "$token" POST /api/admin/users 403 '{"username":"x1","password":"Xx@12345"}'
  expect "$name 新增角色 403" "$token" POST /api/admin/roles 403 '{"name":"x-role","menuCodes":[]}'
done

echo "== 4. operator：配置维护操作（系统维护/用户/角色除外） =="
expect "operator 新增智能体" "$OPERATOR_TOKEN" POST /api/admin/agents 200 '{"id":"audit-agent","name":"审计智能体","model":"default"}'
expect "operator 编辑智能体" "$OPERATOR_TOKEN" PUT /api/admin/agents/audit-agent 200 '{"description":"修改"}'
expect "operator 设默认智能体" "$OPERATOR_TOKEN" POST /api/admin/agents/audit-agent/default 200
expect "operator 恢复默认智能体" "$ADMIN_TOKEN" POST /api/admin/agents/default/default 200
expect "operator 启停智能体" "$OPERATOR_TOKEN" POST /api/admin/agents/audit-agent/toggle 200 '{"enabled":false}'
expect "operator 删除智能体" "$OPERATOR_TOKEN" DELETE /api/admin/agents/audit-agent 200
expect "operator 新增模型" "$OPERATOR_TOKEN" POST /api/admin/models 200 '{"name":"audit-model","provider":"mock","model":"mock-1","enabled":true}'
expect "operator 编辑模型" "$OPERATOR_TOKEN" PUT /api/admin/models/audit-model 200 '{"description":"修改"}'
expect "operator 启停模型" "$OPERATOR_TOKEN" POST /api/admin/models/audit-model/toggle 200 '{"enabled":false}'
expect "operator 删除模型" "$OPERATOR_TOKEN" DELETE /api/admin/models/audit-model 200
expect "operator 停用工具" "$OPERATOR_TOKEN" POST /api/admin/tools/now/toggle 200 '{"enabled":false}'
expect "operator 启用工具" "$OPERATOR_TOKEN" POST /api/admin/tools/now/toggle 200 '{"enabled":true}'
expect "operator 新增 MCP" "$OPERATOR_TOKEN" POST /api/admin/mcp-servers 200 '{"name":"audit-mcp","transport":"http","url":"http://127.0.0.1:9/mcp","enabled":false}'
expect "operator 编辑 MCP" "$OPERATOR_TOKEN" PUT /api/admin/mcp-servers/audit-mcp 200 '{"timeoutSeconds":61}'
expect "operator 启停 MCP" "$OPERATOR_TOKEN" POST /api/admin/mcp-servers/audit-mcp/toggle 200 '{"enabled":false}'
expect "operator 删除 MCP" "$OPERATOR_TOKEN" DELETE /api/admin/mcp-servers/audit-mcp 200
expect "operator 新增技能" "$OPERATOR_TOKEN" POST /api/admin/skills 200 '{"name":"audit-inline","kind":"inline","description":"审计","body":"# 审计技能"}'
expect "operator 编辑技能" "$OPERATOR_TOKEN" PUT /api/admin/skills/audit-inline 200 '{"description":"修改"}'
expect "operator 停用技能" "$OPERATOR_TOKEN" POST /api/admin/skills/toggle/audit-inline 200 '{"enabled":false}'
expect "operator 启用技能" "$OPERATOR_TOKEN" POST /api/admin/skills/toggle/audit-inline 200 '{"enabled":true}'
expect "operator 删除技能" "$OPERATOR_TOKEN" DELETE /api/admin/skills/audit-inline 200
expect_upload "$OPERATOR_TOKEN" /api/admin/skills/import/zip /tmp/not-a-skill.zip 400 "operator 导入技能（权限通过，文件校验 400）"
expect "operator 导入 Git 技能（权限通过，URL 校验 400）" "$OPERATOR_TOKEN" POST /api/admin/skills/import/git 400 '{"url":"not-a-url"}'
expect "operator 切换审批模式" "$OPERATOR_TOKEN" POST /api/approval-mode 200 '{"mode":"all"}'
expect "operator 恢复审批模式" "$ADMIN_TOKEN" POST /api/approval-mode 200 '{"mode":"readonly"}'
expect "operator 新增审批规则" "$OPERATOR_TOKEN" POST /api/approval-rules 200 '{"tool":"write_file","decision":"allow"}'
expect "operator 删除审批规则" "$OPERATOR_TOKEN" DELETE '/api/approval-rules?tool=write_file' 200
expect "operator 禁止重载配置" "$OPERATOR_TOKEN" POST /api/admin/reload 403 '{}'
expect "operator 禁止事务探针" "$OPERATOR_TOKEN" POST /api/admin/database/transaction-probe 403 '{}'
expect "operator 禁止用户管理" "$OPERATOR_TOKEN" GET /api/admin/users 403
expect "operator 禁止角色管理" "$OPERATOR_TOKEN" GET /api/admin/roles 403

echo "== 5. admin：菜单树、系统维护、用户/角色、复制与预览 =="
expect "admin 菜单树" "$ADMIN_TOKEN" GET /api/admin/menus 200
expect "admin 重载配置" "$ADMIN_TOKEN" POST /api/admin/reload 200 '{}'
expect "admin 事务探针" "$ADMIN_TOKEN" POST /api/admin/database/transaction-probe 200 '{}'
expect "admin 用户列表" "$ADMIN_TOKEN" GET /api/admin/users 200
expect "admin 角色列表" "$ADMIN_TOKEN" GET /api/admin/roles 200
expect "admin 新建临时角色" "$ADMIN_TOKEN" POST /api/admin/roles 200 "{\"name\":\"tmpcopy$RANDOM\",\"displayName\":\"临时\",\"menuCodes\":[\"chat\",\"chat.use\"]}"
TMP_ROLE=$(pyget 'import json,sys; print(json.load(sys.stdin)["id"])')
expect "admin 复制角色" "$ADMIN_TOKEN" POST "/api/admin/roles/$TMP_ROLE/copy" 200 "{\"name\":\"tmpcopyf$RANDOM\",\"displayName\":\"临时副本\"}"
COPY_ROLE=$(pyget 'import json,sys; print(json.load(sys.stdin)["id"])')
expect "admin 权限预览" "$ADMIN_TOKEN" GET "/api/admin/roles/$TMP_ROLE/preview" 200
expect "admin 删除复制角色" "$ADMIN_TOKEN" DELETE "/api/admin/roles/$COPY_ROLE" 200
expect "admin 删除临时角色" "$ADMIN_TOKEN" DELETE "/api/admin/roles/$TMP_ROLE" 200
expect "admin 新增智能体" "$ADMIN_TOKEN" POST /api/admin/agents 200 '{"id":"admin-agent","name":"临时智能体","model":"default"}'
expect "admin 删除智能体" "$ADMIN_TOKEN" DELETE /api/admin/agents/admin-agent 200

echo
echo "结果：$PASS 通过 / $FAIL 失败"
if [ "$FAIL" -gt 0 ]; then printf '失败项：\n'; printf '  - %s\n' "${FAILED[@]}"; exit 1; fi
