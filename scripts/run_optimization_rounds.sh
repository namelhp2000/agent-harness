#!/usr/bin/env bash
# 第二轮优化项三轮验证编排：启动真实后端 → 全链路回归 + 五项功能/边界用例 → 重启持久化校验。
# 用法：
#   bash scripts/run_optimization_rounds.sh all
#   bash scripts/run_optimization_rounds.sh 1|2|3
# 证据写入 docs/evidence/optimization-round{N}.txt 与 optimization-restart{N}.txt。
set -uo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DOTNET_BIN="${DOTNET_BIN:-/workspace/.dotnet/dotnet}"
export PATH="$(dirname "$DOTNET_BIN"):$PATH"
export DOTNET_ROOT="$(dirname "$DOTNET_BIN")"
export HARNESS_MODEL_PROVIDER=mock
export HARNESS_ADMIN_PASSWORD='Admin12345!'
export HARNESS_CFG__Seed__AdminMustChangePassword=false
export HARNESS_CFG__Web__ApprovalTimeoutSeconds=8
# 小预算压缩用例：保留条数降到允许的最小值 2，验证目标<=预算时确实能落到预算内。
export HARNESS_CFG__Compaction__MinRetainedMessages=2
DB="/tmp/harness-opt-$(date +%H%M%S).db"
export HARNESS_DB_CONNECTION="Data Source=$DB"
PORT=5170
LOG="/tmp/harness-opt-web.log"
EVID="$ROOT/docs/evidence"
PY=python3
MODE="${1:-all}"
SERVER_PID=""

mkdir -p "$EVID"

wait_health() {
  for _ in $(seq 1 60); do
    if $PY - <<'PY' 2>/dev/null
import json, urllib.request
with urllib.request.urlopen("http://localhost:5170/api/health", timeout=2) as response:
    data = json.loads(response.read())
    raise SystemExit(0 if data.get("status") in ("ok", "healthy", "degraded") else 1)
PY
    then
      return 0
    fi
    sleep 1
  done
  return 1
}

stop_server() {
  pkill -f "AgentHarness.Web.dll" >/dev/null 2>&1 || true
  pkill -f "dotnet run --project src/AgentHarness.Web" >/dev/null 2>&1 || true
  pkill -f "AgentHarness.DemoMcpServer.dll" >/dev/null 2>&1 || true
  for _ in $(seq 1 20); do
    if ! (exec 3<>/dev/tcp/127.0.0.1/$PORT) 2>/dev/null; then
      return 0
    fi
    exec 3>&- 2>/dev/null || true
    sleep 0.5
  done
  pkill -9 -f "AgentHarness.Web.dll" >/dev/null 2>&1 || true
}

start_server() {
  echo "== 启动服务（DB=$DB）=="
  # setsid：服务进入独立会话，避免编排脚本退出时被工具进程组一起等待/回收。
  setsid bash -c "cd '$ROOT' && exec '$DOTNET_BIN' run --project src/AgentHarness.Web --no-build" \
    >>"$LOG" 2>&1 </dev/null &
  SERVER_PID=$!
  if ! wait_health; then
    echo "服务启动失败，日志尾部："
    tail -60 "$LOG"
    return 1
  fi
  echo "服务就绪 pid=$SERVER_PID"
}

run_round1() {
  echo "---- 第一轮：功能 ----"
  $PY "$ROOT/scripts/e2e_full_chain.py" --base http://localhost:$PORT 2>&1 | tee "$EVID/optimization-round1-fullchain.txt"
  local full=${PIPESTATUS[0]}
  $PY "$ROOT/scripts/e2e_optimization_rounds.py" --round 1 --base http://localhost:$PORT 2>&1 | tee "$EVID/optimization-round1.txt"
  local opt=${PIPESTATUS[0]}
  return $(( full != 0 || opt != 0 ))
}

run_round2() {
  echo "---- 第二轮：边界 ----"
  $PY "$ROOT/scripts/e2e_optimization_rounds.py" --round 2 --base http://localhost:$PORT 2>&1 | tee "$EVID/optimization-round2.txt"
  local opt=${PIPESTATUS[0]}

  echo "---- 第二轮：重启持久化 ----"
  $PY "$ROOT/scripts/e2e_optimization_rounds.py" --round restart-before --base http://localhost:$PORT --db "$DB" 2>&1 | tee "$EVID/optimization-restart2-before.txt"
  local before=${PIPESTATUS[0]}
  stop_server
  $PY - "$DB" "/tmp/harness-bg-state.json" <<'PY'
import json, sqlite3, sys
db, path = sys.argv[1], sys.argv[2]
state = json.load(open(path, encoding="utf-8"))
mutate = state.get("mutateId")
if not mutate:
    raise SystemExit("没有可标记的后台任务")
con = sqlite3.connect(db)
con.execute("UPDATE ah_background_tasks SET Status='running', CompletedAt=NULL WHERE Id=?", (mutate,))
con.commit()
con.close()
print("已把任务标记为 running 模拟崩溃：", mutate)
PY
  start_server || return 1
  $PY "$ROOT/scripts/e2e_optimization_rounds.py" --round restart-after --base http://localhost:$PORT --db "$DB" 2>&1 | tee "$EVID/optimization-restart2-after.txt"
  local after=${PIPESTATUS[0]}
  return $(( opt != 0 || before != 0 || after != 0 ))
}

run_round3() {
  echo "---- 第三轮：全量回归 ----"
  $PY "$ROOT/scripts/e2e_full_chain.py" --base http://localhost:$PORT 2>&1 | tee "$EVID/optimization-round3-fullchain.txt"
  local full=${PIPESTATUS[0]}
  $PY "$ROOT/scripts/e2e_optimization_rounds.py" --round 3 --base http://localhost:$PORT 2>&1 | tee "$EVID/optimization-round3.txt"
  local opt=${PIPESTATUS[0]}

  echo "---- 第三轮：重启持久化 ----"
  $PY "$ROOT/scripts/e2e_optimization_rounds.py" --round restart-before --base http://localhost:$PORT --db "$DB" 2>&1 | tee "$EVID/optimization-restart3-before.txt"
  local before=${PIPESTATUS[0]}
  stop_server
  $PY - "$DB" "/tmp/harness-bg-state.json" <<'PY'
import json, sqlite3, sys
db, path = sys.argv[1], sys.argv[2]
state = json.load(open(path, encoding="utf-8"))
mutate = state.get("mutateId")
if not mutate:
    raise SystemExit("没有可标记的后台任务")
con = sqlite3.connect(db)
con.execute("UPDATE ah_background_tasks SET Status='running', CompletedAt=NULL WHERE Id=?", (mutate,))
con.commit()
con.close()
print("已把任务标记为 running 模拟崩溃：", mutate)
PY
  start_server || return 1
  $PY "$ROOT/scripts/e2e_optimization_rounds.py" --round restart-after --base http://localhost:$PORT --db "$DB" 2>&1 | tee "$EVID/optimization-restart3-after.txt"
  local after=${PIPESTATUS[0]}
  return $(( full != 0 || opt != 0 || before != 0 || after != 0 ))
}

echo "验证数据库：$DB"
stop_server
rm -f "$DB" "$DB-shm" "$DB-wal"
start_server || exit 1

STATUS=0
case "$MODE" in
  1) run_round1 || STATUS=1 ;;
  2) run_round2 || STATUS=1 ;;
  3) run_round3 || STATUS=1 ;;
  all)
    run_round1 || STATUS=1
    run_round2 || STATUS=1
    run_round3 || STATUS=1
    ;;
  *) echo "未知模式：$MODE"; STATUS=2 ;;
esac

echo "== 结果：$([ $STATUS -eq 0 ] && echo 全部通过 || echo 存在失败) =="
exit $STATUS
