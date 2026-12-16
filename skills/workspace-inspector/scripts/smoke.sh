#!/usr/bin/env bash
# 统计当前工作区的文件数量，作为技能脚本示例。
set -euo pipefail

root="${1:-.}"
echo "OK workspace-inspector"
echo "root=${root}"
echo "files=$(find "${root}" -maxdepth 2 -type f 2>/dev/null | wc -l | tr -d ' ')"
echo "dirs=$(find "${root}" -maxdepth 2 -type d 2>/dev/null | wc -l | tr -d ' ')"
