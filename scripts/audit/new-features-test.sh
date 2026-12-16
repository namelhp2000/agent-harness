#!/usr/bin/env bash
# 新功能专项验证：BackgroundAgents / MCP 技能源 / 类技能（含权限、降级与前端 API）。
# 用法：先启动 Web（默认 http://127.0.0.1:5170），再运行：
#   BASE=http://127.0.0.1:5170 ADMIN_PASS=Admin@123456 ./scripts/audit/new-features-test.sh
set -uo pipefail
BASE=${BASE:-http://127.0.0.1:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASS=${ADMIN_PASS:-Admin@123456}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: $2"; }
pyget(){ python3 -c "$1" < /tmp/nf-body 2>/dev/null; }

TOKEN=$(curl -sS -m 10 -X POST "$BASE/api/auth/login" -H 'Content-Type: application/json' \
  -d "{\"username\":\"$ADMIN_USER\",\"password\":\"$ADMIN_PASS\"}" \
  | python3 -c 'import sys,json;d=json.load(sys.stdin);print(d.get("token") or d.get("accessToken") or "")')
[ -n "$TOKEN" ] && ok "管理员登录" || { bad "管理员登录" "未拿到令牌"; exit 1; }

call(){ local method=$1 path=$2 data=${3-}
  local args=(-sS -m 120 -o /tmp/nf-body -w '%{http_code}' -X "$method" -H "Authorization: Bearer $TOKEN" "$BASE$path")
  [ -n "$data" ] && args+=(-H 'Content-Type: application/json' -d "$data")
  CODE=$(curl "${args[@]}")
}
check(){ local name=${5:-$4}; call "${2}" "${3}" "${4-}"; if [ "$CODE" = "$1" ]; then ok "$name"; else bad "$name" "期望 $1 实际 $CODE $(head -c 200 /tmp/nf-body)"; fi; }

# ---------- 1. 元数据：三类新能力同时出现 ----------
check 200 GET "/api/meta?agent=default" "meta 可访问"
[ "$(pyget 'import json,sys;d=json.load(sys.stdin);print("yes" if any(s["name"]=="demo-mcp-skill" and s.get("sourceType")=="mcp" for s in d["skills"]) else "no")')" = yes ] \
  && ok "MCP 技能出现在技能清单（sourceType=mcp）" || bad "MCP 技能清单" "$(head -c 200 /tmp/nf-body)"
[ "$(pyget 'import json,sys;d=json.load(sys.stdin);print("yes" if any(s["name"]=="release-notes" and s.get("sourceType")=="class" for s in d["skills"]) else "no")')" = yes ] \
  && ok "类技能出现在技能清单（sourceType=class）" || bad "类技能清单" "$(head -c 200 /tmp/nf-body)"
[ "$(pyget 'import json,sys;d=json.load(sys.stdin);names={t["name"] for t in d["tools"]};need={"background_spawn","background_status","background_result","background_cancel","background_list"};print("yes" if need<=names else "no")')" = yes ] \
  && ok "后台任务 5 个工具已注入" || bad "后台任务工具" "$(head -c 200 /tmp/nf-body)"
[ "$(pyget 'import json,sys;d=json.load(sys.stdin);print("yes" if all(not t["name"].startswith("skills_") for m in d["mcp"] for t in m["tools"]) else "no")')" = yes ] \
  && ok "MCP 技能工具不直接暴露给模型（toolDeny）" || bad "MCP 工具过滤" "$(head -c 200 /tmp/nf-body)"

# ---------- 2. MCP 技能：详情 / 文件树 / 正文 / 资源 / 逃逸防护 ----------
call GET /api/skills/demo-mcp-skill
[ "$CODE" = 200 ] && [ "$(pyget 'import json,sys;d=json.load(sys.stdin);print(d.get("sourceType"))')" = mcp ] \
  && ok "MCP 技能详情 sourceType=mcp" || bad "MCP 技能详情" "$CODE $(head -c 200 /tmp/nf-body)"
check 200 GET "/api/skills/demo-mcp-skill/tree" "MCP 技能文件树"
[ "$(pyget 'import json,sys;d=json.load(sys.stdin);text=str(d);print("yes" if "SKILL.md" in text and "references" in text else "no")')" = yes ] \
  && ok "MCP 技能树包含正文与资源" || bad "MCP 技能树" "$(head -c 200 /tmp/nf-body)"
check 200 GET "/api/skills/demo-mcp-skill/file?path=references%2Fguide.md" "MCP 技能资源读取"
[ "$(pyget 'import json,sys;print("yes" if "MCP 技能资源" in json.load(sys.stdin).get("content","") else "no")')" = yes ] \
  && ok "MCP 资源内容来自 skills_resource" || bad "MCP 资源内容" "$(head -c 200 /tmp/nf-body)"
check 400 GET "/api/skills/demo-mcp-skill/file?path=..%2Fsecret" "MCP 技能路径逃逸 400"

# ---------- 3. 类技能：详情 / 正文 / 资源 / 脚本 ----------
call GET /api/skills/release-notes
[ "$CODE" = 200 ] && [ "$(pyget 'import json,sys;d=json.load(sys.stdin);print(d.get("sourceType"))')" = class ] \
  && ok "类技能详情 sourceType=class" || bad "类技能详情" "$CODE $(head -c 200 /tmp/nf-body)"
check 200 GET "/api/skills/release-notes/tree" "类技能文件树"
check 200 GET "/api/skills/release-notes/file?path=SKILL.md" "类技能正文"
[ "$(pyget 'import json,sys;print("yes" if "发布说明" in json.load(sys.stdin).get("content","") else "no")')" = yes ] \
  && ok "类技能正文来自 C# 类" || bad "类技能正文" "$(head -c 200 /tmp/nf-body)"
check 200 GET "/api/skills/release-notes/file?path=references%2Ftemplate.md" "类技能资源读取"
check 200 GET "/api/skills/release-notes/file?path=scripts%2Fcheck.sh" "类技能脚本浏览"

# ---------- 4. 后台任务：对话派生 -> 回读 -> 列表 / 详情 / 取消 ----------
curl -sS -N -m 120 -X POST "$BASE/api/chat" -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"message":"请帮我派一个后台任务","agent":"default"}' > /tmp/nf-sse.txt
grep -q '^event: run_start' /tmp/nf-sse.txt && ok "后台任务 SSE run_start" || bad "后台任务 SSE" "$(head -c 200 /tmp/nf-sse.txt)"
grep -q '^event: done' /tmp/nf-sse.txt && ok "后台任务 SSE done" || bad "后台任务 SSE done" "$(head -c 200 /tmp/nf-sse.txt)"
[ "$(python3 - <<'PY'
import json
text=''
for line in open('/tmp/nf-sse.txt',encoding='utf-8'):
    line=line.strip()
    if not line.startswith('data: '):
        continue
    try:
        data=json.loads(line[6:])
    except json.JSONDecodeError:
        continue
    if isinstance(data,dict) and isinstance(data.get('text'),str):
        text+=data['text']
print('yes' if '后台任务状态：completed' in text else 'no')
PY
)" = yes ] && ok "模型回读后台结果" || bad "后台结果回读" "$(tail -c 400 /tmp/nf-sse.txt)"

SID=$(python3 - <<'PY'
import json
lines=open('/tmp/nf-sse.txt',encoding='utf-8').read().splitlines()
for i,l in enumerate(lines):
    if l.strip()=='event: done':
        print(json.loads(lines[i+1].strip()[5:].strip())['sessionId']); break
PY
)
[ -n "$SID" ] && ok "拿到后台任务所属会话" || bad "后台任务会话" "未解析"

check 200 GET "/api/background-tasks?session=$SID" "后台任务列表"
[ "$(pyget 'import json,sys;d=json.load(sys.stdin);t=d.get("tasks",[]);print("yes" if d.get("enabled") and t and t[0]["status"]=="completed" and t[0].get("result") else "no")')" = yes ] \
  && ok "后台任务完成且结果可回读" || bad "后台任务结果" "$(head -c 300 /tmp/nf-body)"
TASK_ID=$(pyget 'import json,sys;t=json.load(sys.stdin).get("tasks",[]);print(t[0]["id"] if t else "")')
[ -n "$TASK_ID" ] && ok "拿到后台任务 ID（$TASK_ID）" || bad "后台任务 ID" "为空"

check 200 GET "/api/background-tasks/$TASK_ID" "后台任务详情"
check 200 GET "/api/background-tasks?session=not-exists" "未知会话返回空列表"
[ "$(pyget 'import json,sys;print(len(json.load(sys.stdin).get("tasks",[])))')" = 0 ] \
  && ok "按会话隔离后台任务" || bad "后台任务会话隔离" "$(head -c 200 /tmp/nf-body)"
check 200 POST "/api/background-tasks/$TASK_ID/cancel" "已结束任务取消返回 200"
CODE=$(curl -sS -o /tmp/nf-body -w '%{http_code}' "$BASE/api/background-tasks")
[ "$CODE" = 401 ] && ok "无令牌访问后台任务 401" || bad "后台任务鉴权" "$CODE"

# ---------- 5. 按智能体关闭 MCP 技能源，再恢复 ----------
call GET /api/admin/agents
DEFAULT_ID=$(pyget 'import json,sys;d=json.load(sys.stdin);a=[x for x in d["agents"] if x.get("isDefault")];print(a[0]["id"] if a else "default")')
ORIGINAL_SKILLS=$(python3 -c 'import json,sys;d=json.load(open("/tmp/nf-body"));a=[x for x in d["agents"] if x["id"]==sys.argv[1]];print(json.dumps(a[0]["skills"]) if a else "{}")' "$DEFAULT_ID")
DISABLED_SKILLS=$(python3 -c 'import json,sys;d=json.loads(sys.argv[1]);d["mcpSources"]=["none"];print(json.dumps(d))' "$ORIGINAL_SKILLS")

call PUT "/api/admin/agents/$DEFAULT_ID" "{\"skills\":$DISABLED_SKILLS}"
if [ "$CODE" = 200 ]; then
  ok "按智能体关闭 MCP 技能源（mcpSources=none）"
  check 200 GET "/api/meta?agent=$DEFAULT_ID" "关闭后 meta 可访问"
  [ "$(pyget 'import json,sys;d=json.load(sys.stdin);print("no" if any(s.get("sourceType")=="mcp" for s in d["skills"]) else "yes")')" = yes ] \
    && ok "档案过滤后不再出现 MCP 技能" || bad "档案 MCP 技能过滤" "$(head -c 200 /tmp/nf-body)"
  [ "$(pyget 'import json,sys;d=json.load(sys.stdin);print("yes" if any(s.get("sourceType")=="class" for s in d["skills"]) else "no")')" = yes ] \
    && ok "类技能不受 MCP 过滤影响" || bad "类技能过滤" "$(head -c 200 /tmp/nf-body)"
  call PUT "/api/admin/agents/$DEFAULT_ID" "{\"skills\":$ORIGINAL_SKILLS}"
  [ "$CODE" = 200 ] && ok "恢复智能体技能配置" || bad "恢复技能配置" "$CODE $(head -c 200 /tmp/nf-body)"
else
  bad "按智能体关闭 MCP 技能源" "$CODE $(head -c 200 /tmp/nf-body)"
fi

# ---------- 6. 旧功能快速回归（配置/技能/对话/会话） ----------
check 200 GET "/api/config?agent=default" "配置快照"
check 200 GET "/api/skills/workspace-inspector/tree" "目录技能文件树（旧功能）"
check 400 GET "/api/skills/workspace-inspector/file?path=..%2F..%2Fetc%2Fpasswd" "目录技能逃逸 400（旧功能）"
check 200 GET "/api/sessions" "会话列表（旧功能）"

echo
echo "结果：$PASS 通过 / $FAIL 失败（总计 $((PASS+FAIL))）"
[ "$FAIL" -eq 0 ]
