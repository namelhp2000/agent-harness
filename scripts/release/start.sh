#!/usr/bin/env bash
# Agent Harness 发布包启动脚本：在包根目录执行 dotnet AgentHarness.Web.dll。
set -euo pipefail
cd "$(dirname "$0")"
exec dotnet AgentHarness.Web.dll "$@"
