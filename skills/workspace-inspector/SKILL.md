---
name: workspace-inspector
description: 检查工作区结构、盘点文件类型并给出整理建议。当用户要求"看看项目结构""盘点文件""整理目录"时使用。
license: MIT
metadata:
  version: "1.0"
  language: shell
---

# 工作区检查（Workspace Inspector）

按下列步骤完成一次结构盘点，不要跳步。

## 步骤

1. 用 `list_directory` 从根目录开始查看结构；对可疑目录继续用 `list_directory` 下钻（最多 3 层）。
2. 用 `read_skill_resource` 读取 `references/checklist.md`，按清单逐项检查并记录结论。
3. 需要统计数据时，用 `run_skill_script` 执行 `scripts/smoke.sh`，它会输出文件数量统计。
4. 用 `grep` 检查是否存在明显遗留标记（如 TODO、FIXME、SECRET）。

## 输出格式

- **结构概览**：用缩进列表画出关键目录（不超过 20 行）
- **关键发现**：3-5 条，按重要程度排序
- **建议动作**：可以立即执行的 2-3 条建议

## 注意

- 只读操作，不要修改或删除任何文件。
- 不要读取 `.harness/`、`bin/`、`obj/` 等生成目录的内容。
