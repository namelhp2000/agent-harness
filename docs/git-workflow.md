# Git 工作流

本项目使用单仓库管理后端、前端、文档与脚本。仓库只保存源码、配置模板与文档，
不保存依赖、构建产物、运行期数据库和密钥。

## 1. 分支与基线

- `main`：稳定基线，始终保持可构建、可运行。
- 功能/修复分支：`feature/<主题>`、`fix/<主题>`，完成后合并回 `main`。
- 基线标签：`v<主>.<次>.<修订>-baseline`，使用附注标签（`git tag -a`）。

## 2. 提交信息规范

采用 Conventional Commits：

```text
<type>(<scope>): <一句话说明>

变更：
- ...

验证：
- ...

需求：<对应的用户需求/任务简述>
```

常用 `type`：

| type | 用途 |
| --- | --- |
| `feat` | 新功能 |
| `fix` | 缺陷修复 |
| `refactor` | 不改变行为的重构 |
| `perf` | 性能优化 |
| `docs` | 文档 |
| `test` | 测试/审计脚本 |
| `build` | 构建、依赖、工程配置 |
| `chore` | 仓库维护、忽略规则等 |
| `ci` | 持续集成配置 |

常用 `scope`：`agent`、`chat`、`data`、`web`、`auth`、`logs`、`frontend`、`docs`、`scripts`。

示例：

```text
feat(logs): 补齐异常/操作/登录日志与日志中心

变更：
- 新增三类日志表与异步写入队列
- 新增日志查询/导出/清理 API 与前端页面

验证：
- 离线自测 55/55，在线回归 456/456

需求：补全日志模块，从系统架构层面设计
```

## 3. 任务收尾提交约定

**每次问答产生代码/文档修改后，在该任务结束时必须生成一条对应提交**：

1. 先完成构建与相关验证；
2. `git status` 确认只包含本次任务的预期文件；
3. 用一条提交概括本次改动，提交说明写清“改了什么 + 对应什么需求”；
4. 不把多个互不相关的任务混在同一条提交里；
5. 纯咨询、无文件变更的问答不需要空提交。

## 4. 远端仓库与推送约定

- 远端名称：`gitee`
- 仓库地址：`https://gitee.com/namelhp/agent-harness.git`
- 网页地址：https://gitee.com/namelhp/agent-harness
- 主分支：`main`
- 可见性：私有

约定：

1. **每次修改代码或文档，任务收尾时必须提交一条对应 commit，并推送到 Gitee `main`**；纯咨询、无文件变更的问答不需要空提交。
2. 新增 tag 时随本次推送一并推送，例如 `git push gitee main --tags`；只推代码时至少执行 `git push gitee main`。
3. 推送后验证远端 HEAD 与本地一致：

   ```bash
   git ls-remote gitee refs/heads/main
   git rev-parse HEAD
   ```

4. 凭据不得写入仓库、`.git/config`、remote URL、脚本或文档；使用 askpass、临时 credential helper 或环境变量，命令结束后清理。
5. 推送失败时报告 HTTP 状态或 Git 错误信息、未推送的提交与 tag，不要反复盲重试，也不要强制推送 `main`。

## 5. 提交前检查

```bash
git status --short
git diff --check
dotnet build AgentHarness.sln -c Debug
# 涉及前端时
cd frontend && npm run build
```

确认以下内容没有被加入暂存区：

- `bin/`、`obj/`、`node_modules/`、`dist/`、`wwwroot/`
- `.harness/`、`*.db`、`*.log`
- `.env`、`*.key`、`*.pem`、本地 `appsettings.*.local.json`
- `.dotnet11/`、`.dotnet-home/`、`.npm/`、`.uploads/`、`*.zip`

## 6. 密钥与配置

- 仓库只保存 `appsettings.json` 中的**环境变量名**（如 `apiKeyEnv`），不保存密钥值。
- 密钥通过环境变量注入：`OPENAI_API_KEY`、`AZURE_OPENAI_API_KEY`、`DEEPSEEK_API_KEY` 等。
- 本地覆盖配置使用未纳入版本管理的 `appsettings.*.local.json` 或环境变量。

## 7. 源码分发包

`AgentHarness-src.zip` 是完整源码包，**包含 `.git` 目录**（提交历史、分支、标签），
解压后可直接执行 `git log`、`git status`、`git tag` 查看演进记录，无需重新初始化仓库。

打包仍排除 `bin/`、`obj/`、`node_modules/`、`dist/`、`wwwroot/`、`.harness/`、
`.dotnet11/`、`.dotnet-home/`、`.npm/`、`.uploads/`、数据库、日志和 zip 包本身。

## 8. 常用命令

```bash
git status
git add <路径>
git commit -m "feat(scope): 说明"
git tag -a v0.1.0-baseline -m "基线版本"
git log --oneline --decorate -10
```
