#!/usr/bin/env bash
# 日志中心专项验证：采集正确性、脱敏、过滤/分页、导出、清理二次确认与权限矩阵。
# 用法：BASE=http://localhost:5170 ADMIN_PASSWORD=Admin@123456 ./scripts/audit/log-center-test.sh
set -uo pipefail
BASE=${BASE:-http://localhost:5170}
ADMIN_USER=${ADMIN_USER:-admin}
ADMIN_PASSWORD=${ADMIN_PASSWORD:-Admin@123456}
PASS=0; FAIL=0
ok(){ PASS=$((PASS+1)); echo "  PASS  $1"; }
bad(){ FAIL=$((FAIL+1)); echo "  FAIL  $1 :: ${2:-}"; }
pyget(){ python3 -c "$1" 2>/dev/null; }

TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT
req(){ # req <method> <path> <token> [body] <outfile>
  local method=$1 path=$2 token=$3 body=${4:-} out=$5
  if [ -n "$body" ]; then
    curl -s -o "$out" -w '%{http_code}' -X "$method" "$BASE$path" \
      -H "Authorization: Bearer $token" -H 'Content-Type: application/json' -d "$body"
  else
    curl -s -o "$out" -w '%{http_code}' -X "$method" "$BASE$path" -H "Authorization: Bearer $token"
  fi
}

echo "== 0. 管理员登录 =="
TOKEN=$(curl -s -X POST "$BASE/api/auth/login" -H 'Content-Type: application/json' \
  -d "{\"username\":\"$ADMIN_USER\",\"password\":\"$ADMIN_PASSWORD\"}" | pyget 'import json,sys;print(json.load(sys.stdin).get("token",""))')
[ -n "$TOKEN" ] && ok "管理员登录" || { bad "管理员登录" "$BASE"; exit 1; }
[ "$(req GET /api/admin/logs/stats "$TOKEN" '' "$TMP/stats.json")" = "200" ] && ok "日志统计可读" || bad "日志统计" "$(cat "$TMP/stats.json")"

echo "== 1. 异常采集：受控异常 -> 500 + TraceId + 堆栈落库 =="
CODE=$(req POST /api/admin/logs/probe "$TOKEN" '{}' "$TMP/probe.json")
TRACE=$(pyget 'import json;print(json.load(open("'"$TMP"'/probe.json")).get("traceId",""))')
[ "$CODE" = "500" ] && ok "自检接口返回 500" || bad "自检接口状态" "HTTP $CODE"
[ -n "$TRACE" ] && ok "错误体携带 TraceId（${TRACE:0:8}）" || bad "错误体 TraceId" "$(cat "$TMP/probe.json")"
sleep 1
req GET "/api/admin/logs/errors?traceId=$TRACE&pageSize=5" "$TOKEN" '' "$TMP/err.json" >/dev/null
ERR_KIND=$(pyget 'import json;d=json.load(open("'"$TMP"'/err.json"));print(d["items"][0]["exceptionType"] if d["items"] else "")')
ERR_STACK=$(pyget 'import json;d=json.load(open("'"$TMP"'/err.json"));print("yes" if d["items"] and "InvalidOperationException" in (d["items"][0].get("stackTrace") or "") else "")')
[ "$ERR_KIND" = "System.InvalidOperationException" ] && ok "异常类型已落库" || bad "异常类型" "$ERR_KIND"
[ "$ERR_STACK" = "yes" ] && ok "异常堆栈可查看" || bad "异常堆栈缺失" ""

echo "== 2. 脱敏：创建用户/智能体的密码不入库 =="
U="logaudit$RANDOM"
req POST /api/admin/users "$TOKEN" "{\"username\":\"$U\",\"displayName\":\"日志审计\",\"password\":\"Secret@12345\",\"roleIds\":[],\"mustChangePassword\":false}" "$TMP/user.json" >/dev/null
A="logaudit-agent-$RANDOM"
req POST /api/admin/agents "$TOKEN" "{\"id\":\"$A\",\"name\":\"日志审计\",\"model\":\"default\"}" "$TMP/agent.json" >/dev/null
sleep 1
req GET "/api/admin/logs/operations?module=users&action=create&result=success&keyword=$U&pageSize=5" "$TOKEN" '' "$TMP/ops.json" >/dev/null
OPS_PLAIN=$(pyget 'import json;d=json.load(open("'"$TMP"'/ops.json"));print("leak" if any("Secret@12345" in (i.get("parameters") or "") for i in d["items"]) else "masked")')
OPS_MASK=$(pyget 'import json;d=json.load(open("'"$TMP"'/ops.json"));print("yes" if any("\"password\":\"***\"" in (i.get("parameters") or "") for i in d["items"]) else "no")')
[ "$OPS_PLAIN" = "masked" ] && ok "操作日志未泄露明文密码" || bad "操作日志密码泄露" ""
[ "$OPS_MASK" = "yes" ] && ok "操作日志密码字段显示为 ***" || bad "密码字段未脱敏" ""

echo "== 3. 过滤 / 分页 / 登录日志 =="
req GET "/api/admin/logs/operations?page=1&pageSize=1" "$TOKEN" '' "$TMP/page1.json" >/dev/null
P1=$(pyget 'import json;d=json.load(open("'"$TMP"'/page1.json"));print("%s:%s:%s:%s" % (d["total"], len(d["items"]), d["page"], d["pageSize"]))')
[ "$P1" = "$(echo "$P1" | cut -d: -f1):1:1:1" ] && ok "分页返回 pageSize=1 且 total 一致（$P1）" || bad "分页" "$P1"
curl -s -o "$TMP/login-fail.json" -X POST "$BASE/api/auth/login" -H 'Content-Type: application/json' \
  -d "{\"username\":\"$U\",\"password\":\"Wrong@12345\"}" >/dev/null
sleep 1
req GET "/api/admin/logs/login?action=login.failed&result=failure&keyword=$U&pageSize=5" "$TOKEN" '' "$TMP/logins.json" >/dev/null
LF_REASON=$(pyget 'import json;d=json.load(open("'"$TMP"'/logins.json"));print(d["items"][0].get("reason") if d["items"] else "")')
LF_UA=$(pyget 'import json;d=json.load(open("'"$TMP"'/logins.json"));print("yes" if d["items"] and d["items"][0].get("userAgent") else "")')
LF_TRACE=$(pyget 'import json;d=json.load(open("'"$TMP"'/logins.json"));print("yes" if d["items"] and d["items"][0].get("traceId") else "")')
[ -n "$LF_REASON" ] && ok "登录失败带原因：$LF_REASON" || bad "登录失败原因缺失" ""
[ "$LF_UA" = "yes" ] && ok "登录日志记录 User-Agent" || bad "登录日志 UA" ""
[ "$LF_TRACE" = "yes" ] && ok "登录日志关联 TraceId" || bad "登录日志 TraceId" ""

echo "== 4. 导出 CSV =="
STATUS=$(curl -s -o "$TMP/export.csv" -w '%{http_code}' "$BASE/api/admin/logs/export?kind=operation&module=users&pageSize=10" -H "Authorization: Bearer $TOKEN")
CT=$(curl -s -D - -o /dev/null "$BASE/api/admin/logs/export?kind=login" -H "Authorization: Bearer $TOKEN" | grep -i '^content-type' | tr -d '\r')
[ "$STATUS" = "200" ] && ok "导出接口 200" || bad "导出接口" "HTTP $STATUS"
echo "$CT" | grep -qi 'text/csv' && ok "导出 Content-Type=text/csv" || bad "导出 Content-Type" "$CT"
grep -q '时间,TraceId,级别,模块' "$TMP/export.csv" && ok "操作日志 CSV 表头正确" || bad "CSV 表头" "$(head -1 "$TMP/export.csv")"
grep -q 'Secret@12345' "$TMP/export.csv" && bad "CSV 泄露明文密码" "" || ok "CSV 未泄露明文密码"

echo "== 5. 清理接口二次确认与参数校验 =="
[ "$(req POST /api/admin/logs/cleanup "$TOKEN" '{"kind":"error","days":1}' "$TMP/c1.json")" = "400" ] && ok "缺少 confirm 被拒绝" || bad "confirm 校验" "$(cat "$TMP/c1.json")"
[ "$(req POST /api/admin/logs/cleanup "$TOKEN" '{"kind":"error","days":1,"confirm":true}' "$TMP/c2.json")" = "400" ] && ok "缺少 confirmText 被拒绝" || bad "confirmText 校验" "$(cat "$TMP/c2.json")"
[ "$(req POST /api/admin/logs/cleanup "$TOKEN" '{"kind":"error","days":0,"confirm":true,"confirmText":"CLEAN"}' "$TMP/c3.json")" = "400" ] && ok "过早/非法截止时间被拒绝" || bad "清理时间校验" "$(cat "$TMP/c3.json")"
CODE=$(req POST /api/admin/logs/cleanup "$TOKEN" '{"kind":"error","days":1,"confirm":true,"confirmText":"CLEAN"}' "$TMP/c4.json")
[ "$CODE" = "200" ] && ok "合法清理请求返回 200（$(python3 -c 'import json;print(json.load(open("'"$TMP"'/c4.json"))["deleted"])') 条）" || bad "合法清理" "$(cat "$TMP/c4.json")"

echo "== 6. 权限矩阵：logs.view / logs.export / logs.clean =="
ROLES=$(curl -s "$BASE/api/admin/roles" -H "Authorization: Bearer $TOKEN")
OP_ROLE=$(echo "$ROLES" | pyget 'import json,sys;d=json.load(sys.stdin);print(next((r["id"] for r in d["roles"] if r["name"]=="operator"),""))')
VW_ROLE=$(echo "$ROLES" | pyget 'import json,sys;d=json.load(sys.stdin);print(next((r["id"] for r in d["roles"] if r["name"]=="viewer"),""))')
mkuser(){ local name=$1 pass=$2 role=$3
  if [ -z "$(curl -s "$BASE/api/admin/users" -H "Authorization: Bearer $TOKEN" | pyget "import json,sys;print(next((u['username'] for u in json.load(sys.stdin)['users'] if u['username']=='$name'),''))")" ]; then
    req POST /api/admin/users "$TOKEN" "{\"username\":\"$name\",\"displayName\":\"$name\",\"password\":\"$pass\",\"roleIds\":[\"$role\"],\"mustChangePassword\":false}" "$TMP/mk.json" >/dev/null
  fi
  curl -s -X POST "$BASE/api/auth/login" -H 'Content-Type: application/json' -d "{\"username\":\"$name\",\"password\":\"$pass\"}" | pyget 'import json,sys;print(json.load(sys.stdin).get("token",""))'
}
[ -n "$OP_ROLE" ] && [ -n "$VW_ROLE" ] && ok "内置 operator / viewer 角色存在" || bad "内置角色缺失" ""
OP_TOKEN=$(mkuser logop 'Logop@12345' "$OP_ROLE")
VW_TOKEN=$(mkuser logviewer 'Logview@12345' "$VW_ROLE")
[ -n "$OP_TOKEN" ] && [ -n "$VW_TOKEN" ] && ok "operator / viewer 登录" || bad "角色用户登录" ""
req GET /api/admin/logs/errors "$OP_TOKEN" '' "$TMP/op.json" >/dev/null
[ "$(cat "$TMP/op.json" | pyget 'import json,sys;print(json.load(sys.stdin).get("code",""))')" = "forbidden" ] && ok "operator 无 logs.view（403）" || bad "operator 日志权限" "$(cat "$TMP/op.json")"
req GET /api/admin/logs/errors "$VW_TOKEN" '' "$TMP/vw.json" >/dev/null
[ "$(cat "$TMP/vw.json" | pyget 'import json,sys;print(json.load(sys.stdin).get("code",""))')" = "forbidden" ] && ok "viewer 无 logs.view（403）" || bad "viewer 日志权限" "$(cat "$TMP/vw.json")"
req POST /api/admin/logs/cleanup "$OP_TOKEN" '{"kind":"all","days":1,"confirm":true,"confirmText":"CLEAN"}' "$TMP/opc.json" >/dev/null
[ "$(cat "$TMP/opc.json" | pyget 'import json,sys;print(json.load(sys.stdin).get("code",""))')" = "forbidden" ] && ok "operator 无 logs.clean（403）" || bad "operator 清理权限" "$(cat "$TMP/opc.json")"

echo "== 7. 权限码与菜单同步 =="
CODES=$(curl -s "$BASE/api/admin/menus" -H "Authorization: Bearer $TOKEN" | pyget 'import json,sys;print(",".join(sorted(x["code"] for x in json.load(sys.stdin)["flat"] if x["code"] in ("system.logs","logs.view","logs.export","logs.clean"))))')
[ "$CODES" = "logs.clean,logs.export,logs.view,system.logs" ] && ok "日志菜单/权限码已入库" || bad "日志菜单种子" "$CODES"

echo; echo "结果：$PASS 通过 / $FAIL 失败"; [ "$FAIL" -eq 0 ] || exit 1
