# 运行环境说明（.NET 11）

本文记录本项目当前使用的 .NET 运行环境、安装方式、依赖、环境变量、启动与验证步骤、端口和常见问题。
截至 2026-12-16，项目已从 .NET 9 迁移到 **.NET 11**，Debug / Release 构建、33 条自测、评测套件、数据库持久化、Ollama 兼容链路与 Web 服务均已在新环境下验证通过。

## 1. SDK 与运行时版本

| 项目 | 版本 |
| --- | --- |
| SDK | **11.0.101** |
| 运行时 | `Microsoft.NETCore.App 11.0.1` |
| ASP.NET Core 共享框架 | `Microsoft.AspNetCore.App 11.0.1` |
| 目标框架（全部项目） | **`net11.0`** |
| 语言版本 | `latest`（由 SDK 决定） |
| NuGet 包 | 核心运行时仅 BCL + ASP.NET Core；数据层 `SqlSugarCore 5.1.4.222` |
| Node.js / npm | **22.23.4 / 10.9.9**（仅构建前端需要；生产运行不需要 Node） |

`Directory.Build.props` 统一设置：

```xml
<TargetFramework>net11.0</TargetFramework>
<LangVersion>latest</LangVersion>
<Nullable>enable</Nullable>
<ImplicitUsings>enable</ImplicitUsings>
```

仓库根目录 `global.json` 固定 SDK：

```json
{
  "sdk": {
    "version": "11.0.101",
    "rollForward": "latestFeature",
    "allowPrerelease": false
  }
}
```

如果机器上安装的是其它 11.0.x SDK，`latestFeature` 允许在 11.0 功能带内前滚；若必须严格使用 11.0.101，可把 `rollForward` 改为 `disable`。

## 2. 安装方式

### 2.1 本项目当前安装位置

本次在沙箱内把 SDK 安装到工作区（避免污染系统目录，且被 `.gitignore` 忽略）：

```bash
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
chmod +x /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh \
  --version 11.0.101 \
  --install-dir /workspace/.dotnet11 \
  --no-path
```

安装后验证：

```bash
export DOTNET_ROOT=/workspace/.dotnet11
export PATH="$DOTNET_ROOT:$PATH"
dotnet --version          # 11.0.101
dotnet --list-sdks        # 11.0.101 [/workspace/.dotnet11/sdk]
dotnet --list-runtimes    # Microsoft.NETCore.App 11.0.1 / Microsoft.AspNetCore.App 11.0.1
```

### 2.2 系统级安装（可选）

有 sudo 的机器或 CI 镜像可安装到用户目录或系统目录：

```bash
# 用户目录（无需 sudo）
bash /tmp/dotnet-install.sh --channel 11.0

# 系统目录（需要 sudo）
sudo bash /tmp/dotnet-install.sh --channel 11.0 --install-dir /usr/share/dotnet
sudo ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet
```

Debian/Ubuntu 也可使用 Microsoft 包源安装 `dotnet-sdk-11.0`。安装完成后确保 `dotnet --version` 为 11.0.x。

> 如果机器上同时存在多个 SDK，`global.json` 会让项目优先选择 11.0.101；不要删除该文件，除非你明确要回退到其它大版本。

## 3. 系统依赖

已验证环境：Debian GNU/Linux 13（trixie），x64。

| 依赖 | 用途 | 备注 |
| --- | --- | --- |
| glibc（≥ 2.34 推荐） | .NET 运行时基础 | Debian 13 自带满足 |
| `libssl3` | HTTPS / 加密 | 调用真实模型 HTTPS 时需要 |
| `libicu` | Web 全球化（`InvariantGlobalization=false`） | Web 项目需要；CLI/Core 使用 invariant 模式 |
| `zlib1g` | 压缩 / HTTP | 系统通常自带 |
| `libsqlite3`（随 `SQLitePCLRaw.lib.e_sqlite3` 提供） | 默认 SQLite 持久化 | SqlSugar 的 SQLite 驱动自带原生库，无需系统预装 |
| Node.js 20+ / npm | 构建 Vue 前端 | 当前验证版本 22.23.4 / 10.9.9；仅在 `npm install/build` 时需要 |
| NuGet / npm 网络（首次安装） | 下载 `SqlSugarCore` 与前端依赖 | 还原后缓存在 `~/.nuget/packages`、`frontend/node_modules` |
| `curl` / `unzip` / `zip` | 安装与打包 | 非运行时依赖 |

检查 ICU：

```bash
ldconfig -p | grep libicu
```

如果运行 Web 时报全球化/ICU 相关错误，安装 `libicu-dev` 或 `libicu72`（按发行版包名），或临时把 Web 项目的 `InvariantGlobalization` 改为 `true`（会失去部分区域化行为，时区仍可用 IANA ID）。

## 4. 构建与运行命令

以下命令均需先设置：

```bash
export DOTNET_ROOT=/workspace/.dotnet11
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
cd /workspace
```

### 4.1 还原与构建

```bash
dotnet restore AgentHarness.sln
dotnet build AgentHarness.sln -c Debug
dotnet build AgentHarness.sln -c Release

# 前端（独立工程）
cd frontend
npm install
npm run build          # vue-tsc + vite build，输出到 ../src/AgentHarness.Web/wwwroot
```

当前结果：后端 Debug / Release 均为 **0 警告、0 错误**；前端 `vue-tsc` 通过，Vite 构建成功。

首次还原会从 nuget.org 下载 `SqlSugarCore 5.1.4.222`、`Microsoft.Data.SqlClient`、`SQLitePCLRaw` 等包；前端会从 npm registry（本环境为 npmmirror）下载 Vue / Element Plus / Vite。之后使用本地缓存。若目标环境完全离线，可预先复制 `~/.nuget/packages` 与 `frontend/node_modules`。

配置文件位于 `src/AgentHarness.Web/appsettings.json`，环境覆盖文件同目录。CLI 通过仓库根自动定位；发布后 Web 从输出目录读取。`--config` / `HARNESS_CONFIG` 仍可显式指定。

### 4.2 离线自测（不需要模型密钥）

```bash
HARNESS_MODEL_PROVIDER=mock \
  dotnet run --project src/AgentHarness.Cli -c Debug -- --self-test
```

当前结果：**35/35 通过**（含技能导入、MCP 隔离、数据库建表/CRUD/事务/会话恢复/配置覆盖/Ollama 配置归一化）。

### 4.3 评测套件

```bash
HARNESS_MODEL_PROVIDER=mock \
  dotnet run --project src/AgentHarness.Cli -c Debug -- --eval evals/smoke.json
```

当前结果：**5/5 通过**。

### 4.4 启动 Web 服务

```bash
HARNESS_MODEL_PROVIDER=mock \
  dotnet run --project src/AgentHarness.Web -c Debug
```

访问：

- 控制台：`http://localhost:5170/`（托管 `wwwroot` 中已构建的前端）
- 配置中心：控制台顶栏“配置中心”按钮
- 健康检查：`http://localhost:5170/api/health`

前端开发态（可选）：

```bash
# 终端 1：后端
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Web
# 终端 2：Vite，/api 代理到 5170
cd frontend && npm run dev     # http://localhost:5173/
```

当前环境下已验证：健康检查 `200`、元数据 28 个工具 / 2 个技能 / 1 个 MCP 服务器、SSE 工具调用、审批、会话持久化、MCP 资源读取、Vue 控制台与配置中心 CRUD、Vite 代理均正常。

### 4.5 接入真实模型

```bash
export HARNESS_MODEL_PROVIDER=openai
export HARNESS_MODEL=gpt-4o-mini
export HARNESS_BASE_URL=https://api.openai.com/v1
export HARNESS_API_KEY=sk-***
dotnet run --project src/AgentHarness.Web -c Debug
```

密钥只从环境变量读取，不写入配置、日志或 API 响应。

## 5. 环境变量

完整列表见 [configuration.md](./configuration.md#15-其它环境变量)，常用项：

| 变量 | 说明 | 默认 |
| --- | --- | --- |
| `DOTNET_ROOT` | SDK 安装目录（本地安装时必填） | 系统默认 |
| `HARNESS_MODEL_PROVIDER` | `openai` / `azure-openai` / `deepseek` / `ollama` / `openai-compatible` / `mock` | 配置文件值 |
| `HARNESS_MODEL` | 模型名或 Azure 部署名 | `gpt-4o-mini` |
| `HARNESS_BASE_URL` | OpenAI 兼容端点 | `https://api.openai.com/v1` |
| `HARNESS_API_KEY` | 密钥（也支持 `OPENAI_API_KEY` / `DEEPSEEK_API_KEY` / `AZURE_OPENAI_API_KEY`） | 无 |
| `HARNESS_CONFIG` | 配置文件路径 | `src/AgentHarness.Web/appsettings.json` |
| `HARNESS_AGENT` | 默认智能体档案 | `default` |
| `HARNESS_WEB_PORT` | Web 端口 | `5170` |
| `HARNESS_WEB_HOST` | 监听地址 | `0.0.0.0` |
| `HARNESS_WEB_TOKEN` | Web API 自动化令牌（可选，拥有全部权限） | 未启用 |
| `HARNESS_ADMIN_PASSWORD` | 首次创建 admin 的初始密码 | 随机生成并写 `.harness/initial-admin-password.txt` |
| `HARNESS_JWT_SECRET` | JWT 签名密钥 | `.harness/jwt.key` |
| `HARNESS_JWT_HOURS` | JWT 有效期（小时） | 8 |
| `HARNESS_APPROVAL_MODE` | `readonly` / `all` / `deny` | `readonly` |
| `HARNESS_ENABLE_SHELL` | 是否开启命令执行 | `false` |
| `HARNESS_DB_PROVIDER` | `sqlite` / `mysql` / `postgresql` / `sqlserver` / `oracle` | `sqlite` |
| `HARNESS_DB_CONNECTION` | 数据库连接串 | `Data Source=.harness/harness.db` |
| `HARNESS_DB_ENABLED` | 是否启用数据库 | `true` |
| `HARNESS_SESSIONS_STORE` | `database` / `file` / `memory` | `database` |
| `HARNESS_ENVIRONMENT` | 选择 `appsettings.{环境}.json` | 无 |
| `HARNESS_CFG__<Section>__<Key>` | 任意配置覆盖（最高优先级） | 无 |
| `HARNESS_VERBOSE` | 详细日志 | `false` |

## 6. 端口

| 端口 | 用途 | 说明 |
| --- | --- | --- |
| `5170` | Web 控制台 / API / 静态前端 | 默认；可用 `HARNESS_WEB_PORT` 或 `web.port` 修改 |
| `5173` | Vite 开发服务器 | 仅在 `npm run dev` 时监听；`/api` 代理到 5170 |
| 随机端口 | 测试中的本地 HTTP MCP 模拟服务器 | 自测临时使用，结束后释放 |

检查端口占用：

```bash
ss -ltnp | grep :5170
```

换端口启动：

```bash
HARNESS_WEB_PORT=5180 dotnet run --project src/AgentHarness.Web -c Debug
```

## 7. 常见问题

### 7.1 `dotnet: command not found`

本地安装后没有设置 PATH：

```bash
export DOTNET_ROOT=/workspace/.dotnet11
export PATH="$DOTNET_ROOT:$PATH"
```

### 7.2 `global.json` 找不到 SDK

```
The SDK '11.0.101' specified in global.json was not found
```

安装 11.0.101，或把 `global.json` 的 `version` 改为已安装的 11.0.x，并保留 `rollForward: latestFeature`。不要直接删除 `global.json`，否则可能回退到其它大版本 SDK。

### 7.3 MCP 报 `You must install or update .NET to run this application`

原因通常是配置里仍指向旧框架的示例服务器 DLL（例如历史遗留的 `bin/Debug/net9.0/...`），而机器上只装了 .NET 11。

处理：

1. 清理旧产物并重新构建：
   ```bash
   find src mcp-servers -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
   dotnet restore AgentHarness.sln
   dotnet build AgentHarness.sln -c Debug
   ```
2. 确认 `appsettings.json` 的 MCP `args` 指向 `bin/Debug/net11.0/AgentHarness.DemoMcpServer.dll`。
3. 或让配置指向不存在的旧路径，`ConfigLoader.ResolveMcpArgument` 会在项目目录下寻找同名程序集并选择最新构建。

### 7.4 构建出现 CA2024 警告（异步方法中使用 `EndOfStream`）

.NET 11 新增的分析器规则。本项目已把 `StreamReader.EndOfStream` 改为 `ReadLineAsync` 返回 `null` 判断；若你在扩展代码中遇到，按同样方式改为异步读取即可。

### 7.5 Web 启动失败：端口被占用

```
Failed to bind to address http://0.0.0.0:5170: address already in use
```

```bash
ss -ltnp | grep :5170
kill <pid>
# 或换端口
HARNESS_WEB_PORT=5180 dotnet run --project src/AgentHarness.Web -c Debug
```

### 7.6 `/api/*` 返回 401 或 403

默认启用登录 + RBAC：

- 401：未登录、令牌过期/被撤销、账号被禁用。先通过 `POST /api/auth/login` 获取 JWT，或使用已配置的 `HARNESS_WEB_TOKEN`。
- 403：已登录但权限不足；响应体 `code` 为 `forbidden` 时会带所需权限码，`password_change_required` 表示首次登录需要先改密。

```bash
curl -X POST http://localhost:5170/api/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"<初始密码>"}'
curl -H "Authorization: Bearer $TOKEN" http://localhost:5170/api/meta
```

自动化场景仍可直接使用：

```bash
curl -H "Authorization: Bearer $HARNESS_WEB_TOKEN" http://localhost:5170/api/meta
```

### 7.7 一直显示“离线 Mock 模型”

没有检测到模型密钥，`HarnessRuntimeBuilder.CreateChatClient` 会回退到 `MockChatClient`。设置 `HARNESS_API_KEY`（或对应 provider 的密钥）后重启；`--print-config` 可确认“密钥是否已从环境变量注入”。

### 7.8 文件工具、Shell、HTTP 工具没有出现

检查：

- 全局开关：`tools.enableFileTools` / `tools.shell.enabled` / `tools.http.enabled`；
- 档案白/黑名单：`agents.<id>.tools.include/exclude/excludeCategories`；
- 运行 `--print-config --agent <id>` 或访问 `/api/config?agent=<id>` 查看生效能力。

Shell 默认关闭，需要 `HARNESS_ENABLE_SHELL=1` 或配置 `tools.shell.enabled=true`，并注意审批。

### 7.9 自测失败在时区相关断言

Linux 缺少 tzdata 或使用了不支持的 IANA 时区。安装 `tzdata`，或把 `tools.time.defaultTimezone` 改为本机存在的时区（如 `Asia/Shanghai`）。

### 7.10 数据库相关

- 默认数据库文件：`.harness/harness.db`（SQLite）。启动日志与 `GET /api/admin/database` 会显示实际路径。
- `database.enabled=false`：配置管理 API 变只读，会话回退 `.harness/sessions/*.json`，审批规则回退 `.harness/approval-rules.json`。
- `database.provider=mysql/postgresql` 时需自行准备服务器与账号；连接串密码在诊断接口中显示为 `***`。
- SQLite 报 `database is locked`：同一文件被多个进程同时写入；单机只运行一个 Web 实例，或改用 MySQL/PostgreSQL。
- 想重置系统内置配置但保留用户新增项与会话：调用 `POST /api/admin/seed/run`（body 需 `confirm=true`；force 还需 `confirmText=RESEED`），或执行 `dotnet run --project src/AgentHarness.Cli -- --seed` / `--seed-force`。
- 完全重置：停止服务后删除 `.harness/harness.db*`，重启会重新建表并 seed。

### 7.11 在 .NET 11 下无法成立的场景

当前代码与依赖在 .NET 11 下均可构建运行，未发现必须降级的功能。若目标机器无法安装 .NET 11（例如系统过旧、镜像源不可用），替代方案：

1. **回退到 .NET 9/10**：把 `Directory.Build.props` 的 `TargetFramework` 改为 `net9.0` / `net10.0`，删除或调整 `global.json`，安装对应 SDK 后重新构建。项目只使用兼容 API，代码无需修改（`ReadLineAsync(CancellationToken)` 等 API 在 .NET 9 已存在）。
2. **自包含发布**：在能安装 .NET 11 SDK 的机器上执行
   ```bash
   dotnet publish src/AgentHarness.Web -c Release -r linux-x64 --self-contained true
   ```
   把发布目录复制到目标机器，无需预装运行时；体积会显著增大。
3. **容器化**：使用 `mcr.microsoft.com/dotnet/sdk:11.0` 构建、`mcr.microsoft.com/dotnet/aspnet:11.0` 运行，隔离系统依赖差异。

## 8. 当前验证记录

| 项目 | 命令 | 结果 |
| --- | --- | --- |
| SDK | `dotnet --version` | 11.0.101 |
| 还原 | `dotnet restore AgentHarness.sln` | 成功 |
| Debug 构建 | `dotnet build -c Debug` | 0 警告 / 0 错误 |
| Release 构建 | `dotnet build -c Release` | 0 警告 / 0 错误 |
| 自测 | `--self-test` | 35/35 通过 |
| 数据库 | `GET /api/admin/database` | SQLite，schema v2，8 张表 |
| 数据库 CRUD | `/api/admin/*` | 增删改查、启停、校验、热重载通过 |
| 事务 | `POST /api/admin/database/transaction-probe` | 回滚未留数据、提交可读 |
| 评测 | `--eval evals/smoke.json` | 5/5 通过 |
| Web 健康检查 | `GET /api/health` | 200 |
| Web 元数据 | `GET /api/meta?agent=default` | 28 工具 / 2 技能 / 1 MCP |
| Web 对话 | `POST /api/chat` | SSE 工具调用、审批、done 正常 |
| MCP 资源 | `POST /api/mcp/demo/resource` | 正常返回内容 |
| 会话持久化 | `GET /api/sessions/{id}` | 正常（数据库存储，重启恢复） |
| 配置中心页面 | 浏览器打开配置中心 | 四个标签页、列表、表单正常，无 JS 错误 |

真实模型调用仍需自备 API Key；本环境使用 `HARNESS_MODEL_PROVIDER=mock` 完成验证。
