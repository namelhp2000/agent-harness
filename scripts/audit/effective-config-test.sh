#!/usr/bin/env bash
# 生效配置预览 + 配置保存后运行时生效（工具隔离）专项。
# 用法：BASE=http://localhost:5170 ADMIN_PASSWORD=... ./scripts/audit/effective-config-test.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASSWORD=${ADMIN_PASSWORD:-Admin@123456}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: ${2:-}"; }

TOKEN=$(curl -s -X POST "$BASE/api/auth/login" -H 'Content-Type: application/json' \
  -d "{\"username\":\"$ADMIN_USER\",\"password\":\"$ADMIN_PASSWORD\"}" \
  | python3 -c "import json,sys;print(json.load(sys.stdin).get('token',''))" 2>/dev/null)
[ -n "$TOKEN" ] || { echo "登录失败，无法执行"; exit 1; }
AUTH=(-H "Authorization: Bearer $TOKEN")

# 1. 默认档案生效配置结构
CODE=$(curl -s "${AUTH[@]}" -o /tmp/eff-default.json -w '%{http_code}' "$BASE/api/admin/agents/default/effective")
[ "$CODE" = 200 ] && ok "默认档案生效配置 200" || bad "默认档案生效配置" "code=$CODE"
python3 - <<'PY' && ok "生效配置包含继承来源/工具/技能/模型" || bad "生效配置结构" "字段缺失"
import json
d=json.load(open('/tmp/eff-default.json'))
need={'sources','instructions','model','limits','tools','skills','mcp','compaction','approval','background'}
assert need <= set(d), need-set(d)
assert any(x['field']=='tools.exclude' for x in d['sources'])
assert 'exposed' in d['tools'] and isinstance(d['tools']['exposed'], list)
PY
grep -q '"apiKey"' /tmp/eff-default.json && bad "生效配置泄露密钥字段" || ok "生效配置不含 apiKey 明文"

# 2. 新建测试档案：排除 now
ID="audit_eff_$RANDOM$RANDOM"
body() { python3 - "$1" "$2" "$3" <<'PY'
import json,sys
include,exclude,extra = sys.argv[1], sys.argv[2], sys.argv[3]
print(json.dumps({
  "id": extra, "name": "审计生效配置", "model": "default", "mode": "execute",
  "tools": {"include": [x for x in include.split(',') if x],
            "exclude": [x for x in exclude.split(',') if x],
            "excludeCategories": []},
  "skills": {"include": [], "exclude": [], "additionalPaths": [], "enableScripts": None, "mcpSources": []},
  "mcpServers": [], "enabled": True, "isDefault": False
}, ensure_ascii=False))
PY
}
CODE=$(curl -s "${AUTH[@]}" -H 'Content-Type: application/json' -X POST -d "$(body '' 'now' "$ID")" -o /tmp/eff-create.json -w '%{http_code}' "$BASE/api/admin/agents")
[ "$CODE" = 200 ] && ok "创建测试智能体" || bad "创建测试智能体" "code=$CODE $(head -c 120 /tmp/eff-create.json)"

CODE=$(curl -s "${AUTH[@]}" -o /tmp/eff-agent.json -w '%{http_code}' "$BASE/api/admin/agents/$ID/effective")
[ "$CODE" = 200 ] && ok "测试智能体生效配置 200" || bad "测试智能体生效配置" "code=$CODE"
python3 - <<'PY' && ok "档案黑名单排除 now，并回显继承来源" || bad "运行时工具隔离" "now 仍在暴露列表"
import json
d=json.load(open('/tmp/eff-agent.json'))
names={x['name'] for x in d['tools']['exposed']}
assert 'now' not in names, names
assert d['sources']
PY
CODE=$(curl -s "${AUTH[@]}" -o /tmp/eff-meta.json -w '%{http_code}' "$BASE/api/meta?agent=$ID")
python3 - <<'PY' && ok "meta 与生效配置一致：now 不可见" || bad "meta 工具隔离" "now 仍在 meta"
import json
d=json.load(open('/tmp/eff-meta.json'))
names={x['name'] for x in d.get('tools',[])}
assert 'now' not in names, names
PY

# 3. 改为仅暴露 now（白名单覆盖全局）
CODE=$(curl -s "${AUTH[@]}" -H 'Content-Type: application/json' -X PUT -d "$(body 'now' '' "$ID")" -o /tmp/eff-update.json -w '%{http_code}' "$BASE/api/admin/agents/$ID")
[ "$CODE" = 200 ] && ok "更新档案白名单" || bad "更新档案白名单" "code=$CODE"
CODE=$(curl -s "${AUTH[@]}" -o /tmp/eff-agent2.json -w '%{http_code}' "$BASE/api/admin/agents/$ID/effective")
python3 - <<'PY' && ok "白名单仅暴露 now" || bad "白名单运行时生效" "暴露列表不符"
import json
d=json.load(open('/tmp/eff-agent2.json'))
names={x['name'] for x in d['tools']['exposed']}
assert names == {'now'}, names
PY

# 4. 清理
CODE=$(curl -s "${AUTH[@]}" -X DELETE -o /tmp/eff-delete.json -w '%{http_code}' "$BASE/api/admin/agents/$ID")
[ "$CODE" = 200 ] && ok "删除测试智能体" || bad "删除测试智能体" "code=$CODE"

echo "结果：$PASS 通过 / $FAIL 失败"
[ "$FAIL" -eq 0 ]
