#!/usr/bin/env bash
# 旧功能回归（自动化令牌）：发现、对话/SSE、会话、技能、模型、MCP、配置、插件、数据库、审批、日志。
# 用法：先以 HARNESS_WEB_TOKEN=audit-token-123 启动一个实例，再运行：BASE=http://localhost:5181 ./scripts/audit/legacy-regression.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5181}
TOKEN=${TOKEN:-audit-token-123}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: $2"; }
call(){ local method=$1 path=$2 data=${3-}
  local args=(-sS -m 90 -o /tmp/lg-body -w '%{http_code}' -X "$method" -H "Authorization: Bearer $TOKEN" "$BASE$path")
  [ -n "$data" ] && args+=(-H 'Content-Type: application/json' -d "$data")
  CODE=$(curl "${args[@]}"); BODY=$(cat /tmp/lg-body)
}
check(){ local name=${5:-$4}; call "${2}" "${3}" "${4-}"; if [ "$CODE" = "$1" ]; then ok "$name"; else bad "$name" "期望 $1 实际 $CODE $(head -c 160 /tmp/lg-body)"; fi; }
pyget(){ python3 -c "$1" < /tmp/lg-body 2>/dev/null; }

CODE=$(curl -sS -o /tmp/lg-body -w '%{http_code}' "$BASE/api/agents")
[ "$CODE" = 401 ] && ok "无令牌访问返回 401" || bad "无令牌" "$CODE"
call GET /api/health
[ "$(pyget 'import json,sys;print(json.load(sys.stdin)["database"]["schemaVersion"])')" -ge 5 ] && ok "schema v5" || bad "schema" "$BODY"
check 200 GET /api/agents "智能体列表"
check 200 GET /api/meta?agent=default "meta 工具/技能"
check 200 GET /api/config?agent=default "配置快照"
check 200 GET /api/admin/plugins "插件总览"
check 200 GET /api/admin/database "数据库状态"

BEFORE=$(wc -l < /workspace/.harness/journal.jsonl 2>/dev/null || echo 0)
curl -sS -N -m 90 -X POST "$BASE/api/chat" -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"message":"回归测试：介绍你自己","agent":"default"}' > /tmp/lg-sse.txt
grep -q '^event: run_start' /tmp/lg-sse.txt && ok "SSE run_start" || bad "SSE run_start" "$(head -c 120 /tmp/lg-sse.txt)"
grep -q '^event: delta' /tmp/lg-sse.txt && ok "SSE delta" || bad "SSE delta" "$(head -c 120 /tmp/lg-sse.txt)"
grep -q '^event: done' /tmp/lg-sse.txt && ok "SSE done" || bad "SSE done" "$(head -c 120 /tmp/lg-sse.txt)"
SID=$(python3 - <<'PY'
import json
lines=open('/tmp/lg-sse.txt',encoding='utf-8').read().splitlines()
for i,l in enumerate(lines):
    if l.strip()=='event: done':
        print(json.loads(lines[i+1].strip()[5:].strip())['sessionId']); break
PY
)
[ -n "$SID" ] && ok "拿到会话 ID" || bad "会话 ID" "未解析"
check 200 GET "/api/sessions/$SID" "会话详情"
check 200 PATCH "/api/sessions/$SID" '{"title":"回归会话"}' "重命名会话"
check 200 GET /api/sessions "会话列表"
AFTER=$(wc -l < /workspace/.harness/journal.jsonl 2>/dev/null || echo 0)
if [ -n "$SID" ] && grep -q "$SID" /workspace/.harness/journal.jsonl 2>/dev/null; then
  ok "审计日志包含本次会话（$BEFORE->$AFTER）"
else
  bad "审计日志包含本次会话" "$BEFORE->$AFTER sid=$SID"
fi

check 200 GET /api/admin/skills "技能配置"
check 200 GET /api/skills/workspace-inspector/tree "技能文件树"
check 200 GET "/api/skills/workspace-inspector/file?path=SKILL.md" "技能文件内容"
check 400 GET "/api/skills/workspace-inspector/file?path=..%2F..%2Fetc%2Fpasswd" "技能路径逃逸 400"

check 200 GET /api/admin/models "模型列表"
check 200 POST /api/admin/models '{"name":"legacy-tmp","provider":"mock","model":"mock-1"}' "创建模型"
check 200 PUT /api/admin/models/legacy-tmp '{"description":"回归"}' "模型部分更新"
check 200 DELETE /api/admin/models/legacy-tmp "删除模型"

check 200 POST /api/mcp/demo/call '{"tool":"demo__sum_numbers","arguments":{"numbers":[3,4]}}' "MCP 工具调用"
[ "$(pyget 'import json,sys;d=json.load(sys.stdin);print("6" if d["ok"] and "7" in d["text"] else "no")')" = 6 ] && ok "MCP 结果正确" || bad "MCP 结果" "$(head -c 120 /tmp/lg-body)"
check 200 POST /api/approval-mode '{"mode":"all"}' "切换审批模式"
check 200 POST /api/approval-mode '{"mode":"readonly"}' "恢复审批模式"
check 200 POST /api/approval-rules '{"tool":"write_file","decision":"allow"}' "新增审批规则"
check 200 DELETE '/api/approval-rules?tool=write_file' "删除审批规则"
check 200 DELETE "/api/sessions/$SID" "删除会话"
check 404 GET "/api/sessions/$SID" "删除后 404"

echo; echo "结果：$PASS 通过 / $FAIL 失败"; [ "$FAIL" -eq 0 ] || exit 1
