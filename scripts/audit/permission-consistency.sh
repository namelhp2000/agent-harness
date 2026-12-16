#!/usr/bin/env bash
# 静态一致性检查：权限码 ↔ 菜单目录 ↔ 数据库，以及 /api 路由 ↔ RBAC 映射。
# 目的：在“默认拒绝”之外再加一道 CI 闸门，避免新增接口忘记登记权限码。
# 用法：BASE=http://localhost:5170 ADMIN_PASSWORD=... ./scripts/audit/permission-consistency.sh
set -uo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASSWORD=${ADMIN_PASSWORD:-Admin@123456}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: ${2:-}"; }

TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT

# 1) 菜单目录中的权限码（seed/core 是定义源）
python3 - "$ROOT/seed/core/10-menus.json" > "$TMP/menu-codes.txt" <<'PY'
import json, sys
data = json.load(open(sys.argv[1], encoding='utf-8'))
print('\n'.join(sorted({item['code'] for item in data['menus']})))
PY
MENU_COUNT=$(wc -l < "$TMP/menu-codes.txt")
[ "$MENU_COUNT" -gt 50 ] && ok "菜单目录解析到 $MENU_COUNT 个权限码" || bad "菜单目录解析" "MENU_COUNT=$MENU_COUNT"

# 2) 后端 RBAC 映射引用的权限码：所有带点的码必须存在于菜单目录
grep -oE '"[a-z][a-z0-9._-]*\.[a-z0-9._-]+"' "$ROOT/src/AgentHarness.Web/RbacMiddleware.cs" \
  | tr -d '"' | grep -v '^harness\.' | sort -u > "$TMP/rbac-codes.txt"
MISSING_RBAC=$(comm -23 "$TMP/rbac-codes.txt" "$TMP/menu-codes.txt")
if [ -z "$MISSING_RBAC" ]; then ok "RbacMiddleware 的权限码全部存在于菜单目录"; else bad "RBAC 权限码未登记" "$(echo "$MISSING_RBAC" | tr '\n' ' ')"; fi

# 3) 前端按钮/页面权限码：can('x')、code="x"、code: 'x'、canAny(...)
grep -rhoE "can\('[a-z][a-z0-9._-]+'\)|code=\"[a-z][a-z0-9._-]+\"|code: '[a-z][a-z0-9._-]+'|canAny\([^)]*\)" \
  "$ROOT/frontend/src" 2>/dev/null \
  | grep -oE "'[a-z][a-z0-9._-]+'|\"[a-z][a-z0-9._-]+\"" | tr -d "'\"" | sort -u > "$TMP/frontend-codes.txt"
MISSING_FE=$(comm -23 "$TMP/frontend-codes.txt" "$TMP/menu-codes.txt")
if [ -z "$MISSING_FE" ]; then ok "前端引用的权限码全部存在于菜单目录"; else bad "前端权限码未登记" "$(echo "$MISSING_FE" | tr '\n' ' ')"; fi

# 4) 数据库中的菜单必须覆盖代码目录（允许自定义节点）
TOKEN=$(curl -s -X POST "$BASE/api/auth/login" -H 'Content-Type: application/json' \
  -d "{\"username\":\"$ADMIN_USER\",\"password\":\"$ADMIN_PASSWORD\"}" \
  | python3 -c "import json,sys;print(json.load(sys.stdin).get('token',''))" 2>/dev/null)
if [ -z "$TOKEN" ]; then
  bad "登录失败，跳过数据库核对" "$BASE"
else
  curl -s "$BASE/api/admin/menus" -H "Authorization: Bearer $TOKEN" \
    | python3 -c "import json,sys;print('\n'.join(x['code'] for x in json.load(sys.stdin)['flat']))" | sort -u > "$TMP/db-codes.txt"
  MISSING_DB=$(comm -23 "$TMP/menu-codes.txt" "$TMP/db-codes.txt")
  if [ -z "$MISSING_DB" ]; then ok "数据库 ah_menus 覆盖全部代码目录节点"; else bad "数据库缺少菜单" "$(echo "$MISSING_DB" | tr '\n' ' ')"; fi
fi

# 5) 路由覆盖：每个 /api 路由的前两段必须有 RBAC 映射（/api/auth 与 /api/health 例外）
grep -rhoE '"/api/[^"]*"' "$ROOT/src/AgentHarness.Web"/*.cs \
  | tr -d '"' | sed -E 's#^/api/([^/]+).*#/api/\1#; s#^/api/(admin)/([^/]+).*#/api/\1/\2#' \
  | sort -u > "$TMP/routes.txt"
grep -oE '"/api/[^"]*"' "$ROOT/src/AgentHarness.Web/RbacMiddleware.cs" \
  | tr -d '"' | sed -E 's#^/api/([^/]+).*#/api/\1#; s#^/api/(admin)/([^/]+).*#/api/\1/\2#' \
  | sort -u > "$TMP/mapped.txt"
printf '/api/auth\n/api/health\n' >> "$TMP/mapped.txt"
sort -u -o "$TMP/mapped.txt" "$TMP/mapped.txt"
UNMAPPED=$(comm -23 "$TMP/routes.txt" "$TMP/mapped.txt")
if [ -z "$UNMAPPED" ]; then ok "全部 /api 路由前缀都有 RBAC 映射（$(wc -l < "$TMP/routes.txt") 个）"; else bad "存在未映射路由" "$(echo "$UNMAPPED" | tr '\n' ' ')"; fi

# 6) 在线默认拒绝：未登记路径返回 403 unmapped_endpoint
if [ -n "$TOKEN" ]; then
  CODE=$(curl -s -o "$TMP/deny.json" -w '%{http_code}' "$BASE/api/admin/__unregistered__" -H "Authorization: Bearer $TOKEN")
  KIND=$(python3 -c "import json;print(json.load(open('$TMP/deny.json')).get('code',''))" 2>/dev/null)
  if [ "$CODE" = "403" ] && [ "$KIND" = "unmapped_endpoint" ]; then ok "在线默认拒绝生效（403 unmapped_endpoint）"; else bad "在线默认拒绝" "HTTP $CODE code=$KIND"; fi
fi

echo; echo "结果：$PASS 通过 / $FAIL 失败"; [ "$FAIL" -eq 0 ] || exit 1
