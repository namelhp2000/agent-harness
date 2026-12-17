# SQL Server 启动与验证手册

本文记录在 Linux 上启动 SQL Server、用真实实例运行 AgentHarness，以及完整验收链路。
优先推荐容器或 systemd；文末也给出无 systemd / 无容器环境的手工启动方式与注意事项。

## 1. 连接信息

本地/开发验证建议使用 SQL 登录：

```text
Server=localhost,1433;Database=AgentHarness;User Id=sa;Password=<强密码>;TrustServerCertificate=True;Encrypt=False;Connect Timeout=30
```

| 项 | 说明 |
| --- | --- |
| 账号 | `sa` 仅用于本地验证；生产请创建独立登录并只授予目标库权限 |
| 数据库 | `AgentHarness`，不存在时由 SqlSugar `CreateDatabase` 或手工 `CREATE DATABASE` 创建 |
| 加密 | `Encrypt=False;TrustServerCertificate=True` 仅限本地自签证书；生产使用有效证书并开启加密 |
| 驱动 | `Microsoft.Data.SqlClient`（应用内置） |
| 字符集 | 应用通过 `SqlServerCodeFirstNvarchar=true` 生 `nvarchar(n)`，大文本升级为 `nvarchar(max)` |

环境变量方式（推荐，避免把密码写进配置文件）：

```bash
export HARNESS_DB_PROVIDER=sqlserver
export HARNESS_DB_CONNECTION='Server=localhost,1433;Database=AgentHarness;User Id=sa;Password=***;TrustServerCertificate=True;Encrypt=False;Connect Timeout=30'
```

## 2. 标准启动方式

### 2.1 systemd（官方 Linux 安装）

```bash
sudo /opt/mssql/bin/mssql-conf setup
sudo systemctl enable --now mssql-server
systemctl status mssql-server
```

### 2.2 Docker（推荐用于开发机）

```bash
docker run -d --name harness-mssql \
  -e ACCEPT_EULA=Y \
  -e MSSQL_PID=Developer \
  -e MSSQL_SA_PASSWORD='<强密码>' \
  -p 1433:1433 \
  -v mssql-data:/var/opt/mssql \
  mcr.microsoft.com/mssql/server:2022-latest
```

### 2.3 无 systemd / 无容器的直接启动（本次验证环境）

本次环境为 Debian 13、无 systemd、无 Docker，采用“解包官方 Ubuntu 22.04 包 + 直接运行 sqlservr”：

```bash
# 1. 下载并解包（完整包约 290 MB）
curl -fL -o /tmp/mssql-server.deb \
  https://packages.microsoft.com/ubuntu/22.04/mssql-server-2022/pool/main/m/mssql-server/mssql-server_16.0.4315.2-1_amd64.deb
sudo mkdir -p /opt/mssql /var/opt/mssql /opt/mssql/lib-ubuntu
dpkg-deb -x /tmp/mssql-server.deb /tmp/mssql-extract
sudo cp -a /tmp/mssql-extract/opt/mssql/. /opt/mssql/

# 2. 补齐 Ubuntu 22.04 运行库（libc++1 / libc++abi1 / libldap-2.5-0 / libsss-nss-idmap0）
#    从 archive.ubuntu.com 下载对应 deb 后解包到 /tmp/ubuntu-libs，再复制 .so 到 lib-ubuntu
sudo cp -a /tmp/ubuntu-libs/usr/lib/x86_64-linux-gnu/*.so* /opt/mssql/lib-ubuntu/

# 3. 运行用户与数据目录
sudo useradd -U -M -r -s /bin/bash -d /var/opt/mssql mssql
sudo chown -R mssql:mssql /var/opt/mssql
sudo chmod -R a+rX /opt/mssql
```

再直接运行：

```bash
sudo taskset -c 0 sudo -u mssql env \
  ACCEPT_EULA=Y \
  MSSQL_SA_PASSWORD='<强密码>' \
  MSSQL_PID=Developer \
  MSSQL_TCP_PORT=1433 \
  MSSQL_MEMORY_LIMIT_MB=3072 \
  LD_LIBRARY_PATH=/opt/mssql/lib-ubuntu:/opt/mssql/lib \
  /opt/mssql/bin/sqlservr
```

验证端口与版本：

```bash
ss -ltnp | grep 1433
sqlcmd -S localhost,1433 -U sa -P '<强密码>' -C -Q "SELECT @@VERSION"
```

#### 本环境注意事项：CPU 拓扑

该沙箱只暴露 `0,236-239` 这组非连续 CPU，SQL Server PAL 在启动时断言
`remainingProcessors == 0`，进程退出码 1。用 `taskset -c 0` 绑定到单 CPU 后可稳定启动。
这是虚拟化环境的 CPU 拓扑限制，不是应用代码问题；普通 2-4 核机器或容器不会遇到。
如果必须多核，请在 CPU 编号连续（0-N）的宿主机/容器中运行。

其他注意事项：

- SQL Server 需要写 `/var/opt/mssql`，直接启动时确保该目录属于运行用户（本次为 `mssql`）。
- 直接启动方式没有 systemd 守护，进程退出后需重新执行；生产请使用 systemd 或容器重启策略。
- 无 systemd 时 `mssql-conf setup` 不可用，首次初始化通过 `ACCEPT_EULA/MSSQL_SA_PASSWORD/MSSQL_PID` 环境变量完成。
- 内存至少 2 GB；本环境设置 `MSSQL_MEMORY_LIMIT_MB=3072`。

## 3. 启动应用

```bash
export HARNESS_WEB_PORT=5172
export HARNESS_MODEL_PROVIDER=mock
export HARNESS_ADMIN_PASSWORD='Admin@12345'
export HARNESS_DB_PROVIDER=sqlserver
export HARNESS_DB_CONNECTION='Server=localhost,1433;Database=AgentHarness;User Id=sa;Password=***;TrustServerCertificate=True;Encrypt=False;Connect Timeout=30'

dotnet src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll
```

首次启动会依次执行：

1. 读取 `schema.version`（表不存在返回 0）；
2. CodeFirst 建 21 张 `ah_*` 表、主键、默认值、索引、表/字段描述；
3. `ApplySqlServerTextCompatibility()` 将 15 个大文本列升级为 `nvarchar(max)`；
4. 执行代码种子（菜单/角色/管理员/平台/内容/演示）；
5. 创建初始管理员（`HARNESS_ADMIN_PASSWORD`，未设置时随机生成并写入 `.harness/initial-admin-password.txt`）。

> 默认值在 SQL Server 建表前由 `NormalizeSqlServerColumnDefault()` 剥掉一层引号，
> 避免 SqlSugar 生成 `DEFAULT ''default''`（SQL Server 错误 142）。

## 4. 验收清单

```bash
BASE=http://localhost:5172

# 健康与数据库状态
curl -s $BASE/api/health | jq '.database'

# 表数量、schema 版本
sqlcmd -S localhost,1433 -U sa -P '<强密码>' -C -d AgentHarness -Q \
  "SELECT COUNT(*) FROM sys.tables WHERE name LIKE 'ah_%';
   SELECT [Value] FROM ah_meta WHERE [Key]='schema.version';"

# 种子数据量（standard profile）
sqlcmd -S localhost,1433 -U sa -P '<强密码>' -C -d AgentHarness -Q \
  "SELECT 'agents',COUNT(*) FROM ah_agents UNION ALL
   SELECT 'models',COUNT(*) FROM ah_models UNION ALL
   SELECT 'menus',COUNT(*) FROM ah_menus;"

# 登录（首次会返回 mustChangePassword=true）
curl -s -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"Admin@12345"}' \
  $BASE/api/auth/login
```

> 首次登录返回 `mustChangePassword=true` 属预期；改密后旧令牌失效。

健康与就绪探针（无需登录，可直接配给负载均衡/编排系统）：

```bash
# 详细诊断：保留原有字段，新增 instance/startedAt/startupMs/uptimeSeconds
curl -s $BASE/api/health | jq '{status, instance, startupMs, uptimeSeconds, database}'

# 存活探针：只表示进程在运行，不做依赖检查；停机中返回 status=stopping 但仍为 200
curl -s -o /dev/null -w '%{http_code}\n' $BASE/api/health/live

# 就绪探针：SQL Server 探活（SELECT 1，2 秒超时）
curl -s -i $BASE/api/health/ready | head -n 1
curl -s $BASE/api/health/ready | jq '{status, checks}'
```

| 场景 | live | ready | 处理 |
| --- | --- | --- | --- |
| 正常 | 200 `alive` | 200 `ready`，`checks.database=ok` | 正常接流量 |
| SQL Server 重启/网络中断 | 200 `alive` | 503 `unready`，`checks.database=failed` | 从负载均衡摘流，恢复后自动回切 |
| 进程收到 SIGTERM | 200 `stopping` | 503 `stopping` | 停止转发，等待 drain 完成 |
| 未启用数据库 | 200 `alive` | 200 `ready`，`checks.database=skipped` | 正常接流量 |

> 编排配置建议：`live` 用于重启判定，`ready` 用于摘流；`failureThreshold` 设为 2-3，
> 避免 SQL Server 瞬时抖动导致全部实例同时摘流。多实例需显式设置 `HARNESS_INSTANCE_ID`。

专项脚本：`BASE=http://localhost:5172 ./scripts/audit/health-ha-test.sh`（14 项检查）。

完整在线回归（本环境实测）：
```bash
BASE=http://localhost:5172 ./scripts/audit/auth-flow.sh
BASE=http://localhost:5172 ./scripts/audit/permission-consistency.sh
BASE=http://localhost:5172 ./scripts/audit/config-matrix-test.sh
BASE=http://localhost:5172 ./scripts/audit/rbac-menu-matrix.sh
BASE=http://localhost:5172 ./scripts/audit/menu-admin-test.sh
BASE=http://localhost:5172 ./scripts/audit/module-hardening-test.sh
BASE=http://localhost:5172 ./scripts/audit/security-gap-test.sh
BASE=http://localhost:5172 ./scripts/audit/new-features-test.sh
BASE=http://localhost:5172 ./scripts/audit/log-center-test.sh
# legacy 需要静态令牌实例（5181 + HARNESS_WEB_TOKEN=audit-token-123）
./scripts/audit/legacy-regression.sh
```

重启后复查：

```bash
# 1. 会话仍在
curl -s -H "Authorization: Bearer $TOKEN" $BASE/api/sessions/$SID

# 2. 配置修改仍在
curl -s -H "Authorization: Bearer $TOKEN" $BASE/api/admin/models

# 3. 日志仍在
sqlcmd ... -Q "SELECT COUNT(*) FROM ah_operation_logs; SELECT COUNT(*) FROM ah_error_logs;"
```

## 5. 本次真实实例验证结果

| 项目 | 结果 |
| --- | --- |
| SQL Server 版本 | SQL Server 2022 Developer Edition（16.0.4315.2） |
| CodeFirst | 21 张 `ah_*` 表；21 个主键；88 个默认值；49 个自定义索引；15 个大文本列升级为 `nvarchar(max)` |
| schema 版本 | v10 |
| 种子（standard） | agents 4 / models 6 / tools 28 / mcp 1 / skills 2 / menus 72 / roles 3 / rules 7 / users 1 |
| 认证 | 29/29 |
| 权限一致性 | 6/6 |
| 配置矩阵 | 177/177 |
| RBAC / 菜单 / 加固 / 安全 / 新功能 / 日志 | 30 + 45 + 20 + 55 + 39 + 26，全部通过 |
| legacy | 31/31 |
| 重启持久化 | 会话标题、模型描述修改、操作日志数量均保留 |
| SQLite 回归 | 离线自测 59/59；在线 456/456 |
| 健康探针 | `/api/health` 200；`/live` 200 `alive`；`/ready` 200 `ready` + `checks.database=ok`（SQLite 实例实测 14/14 × 9） |

## 6. 常见问题

| 现象 | 处理 |
| --- | --- |
| `remainingProcessors == 0` | 用 `taskset -c 0` 绑定连续编号 CPU；或改用 CPU 编号正常的宿主机/容器 |
| `对象名 'ah_meta' 无效` | 已修复：`ReadSchemaVersion` 先判断表是否存在；确认使用最新构建 |
| `约束 'TABLE' 的定义中有语法错误` | 已修复：SQL Server 建表前归一化默认值引号；确认使用最新构建 |
| 登录 401 | 首次密码来自 `HARNESS_ADMIN_PASSWORD` 或 `.harness/initial-admin-password.txt` |
| `/api/health/ready` 返回 503 | `live` 仍 200 说明进程正常：检查 SQL Server 是否在运行、连接串/防火墙/登录权限；`status=stopping` 表示进程正在停机 |
| `ALTER TABLE` 权限不足 | 给应用登录授予目标库 `ALTER` 权限，或由 DBA 预建表 |
| 扩展属性失败 | SqlSugar 默认使用 `dbo` schema；确保登录默认 schema 为 `dbo` |
