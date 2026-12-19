# Agent Harness 安全与稳定性审计（2026-12-16）

## 1. 范围与方法

审计对象：`src/` 下 8 个 .NET 项目与 `frontend/`，重点覆盖 Web 入口、认证/RBAC、文件与技能、HTTP/MCP、日志、配置、后台任务与数据库。

方法：

1. 代码走查：按攻击面检索危险 API（`Process.Start`、`HttpClient`、`File.*`、`Path.Combine`、`ZipFile`、`Assembly.Load`、原始 SQL、`Redirect`）。
2. 动态验证：`scripts/audit/security-audit.sh` 17 项、既有 456 项全量回归、离线自测 59 项。
3. 依赖扫描：`dotnet list package --vulnerable --include-transitive`、`npm audit --registry=https://registry.npmjs.org`。
4. 浏览器验证：新增 CSP 后登录页正常渲染。

限制：未做模糊测试、渗透测试、SAST 平台扫描；SQL Server 实例本轮未重装；MCP/插件属于部署方信任边界，未做恶意二进制分析。

## 2. 结论摘要

| 级别 | 数量 | 状态 |
| --- | --- | --- |
| 高 | 3 | 已修复并验证 |
| 中 | 7 | 已修复并验证 |
| 低 | 10 | 已记录，给出计划 |
| 依赖漏洞 | 3 个 npm 中危（修复前） | 已升级至 0 |

构建 0 警告 / 0 错误；三轮安全专项 17/17、全量回归 456/456、健康 14/14；离线自测 59/59 × 3。

## 3. 高危问题与修复

### H1. `http_get` SSRF（可访问回环、私网与云元数据）

- 位置：`src/AgentHarness.Core/Tools/WebTools.cs`
- 问题：空 `allowedHosts` 被解释为“不限制”，仅校验 scheme；`HttpClient` 自动跟随重定向，可 302 到 `169.254.169.254` 或内网；响应体无上限。
- 影响：智能体被提示注入后可读取云元数据/内网服务，造成凭据泄露或内网探测。
- 修复：
  1. 未显式配置允许列表时，解析 DNS 并拒绝回环、私网、链路本地、CGNAT、保留/文档段、组播与云元数据地址；
  2. 关闭自动重定向，逐跳校验，最多 5 次；
  3. 拒绝 URL 内嵌用户名/密码；
  4. 响应体按字节上限（默认 2 MB）读取，超限截断；
  5. 显式 `allowedHosts` 仍可放行内网主机，保持企业内网可用。
- 兼容性：端点与配置键不变；语义由“空=不限”收紧为“空=仅公网”，需访问内网时在 `tools.http.allowedHosts` 显式列出。
- 验证：自测新增回环与 `169.254.169.254` 拦截断言；`docs/configuration.md` 已更新。

### H2. 技能文件接口符号链接逃逸（任意文件读取）

- 位置：`src/AgentHarness.Core/Skills/SkillBrowser.cs`
- 问题：`ReadFileAsync` 只校验叶节点是否为符号链接，未校验中间目录；`skill/link-outside/secret.txt` 可绕过并读取技能目录外文件。
- 影响：拥有 `skills.browse` 的用户或恶意导入技能可读取 `.harness/jwt.key`、数据库文件等。
- 修复：逐段解析符号链接，解析后的真实路径必须仍在技能根目录内；根目录本身也先解析真实路径。
- 验证：自测增加“通过符号链接目录读取外部文件应被拒绝”。

### H3. 恶意技能仓库符号链接复制（宿主机文件进入技能目录）

- 位置：`src/AgentHarness.Hosting/SkillImporter.cs`
- 问题：`CopyDirectory` 使用 `AllDirectories` 遍历并复制文件，git clone 产生的符号链接会被当作普通文件复制目标内容；扫描 `SKILL.md` 也可能遍历链接目录。
- 影响：攻击者提交含 `passwd -> /etc/passwd` 的仓库，管理员导入后可通过技能文件接口读取宿主机文件。
- 修复：
  1. `CopyDirectory` 递归时跳过 `ReparsePoint` 文件与目录；
  2. 技能扫描改为自行遍历，跳过符号链接目录与 `.git`；
  3. 复制文件数与总字节设上限。
- 验证：全量回归技能导入用例通过；符号链接复制路径由代码审查与自测覆盖。

## 4. 中危问题与修复

| 编号 | 问题 | 位置 | 修复 |
| --- | --- | --- | --- |
| M1 | `/api/config` 诊断 JSON 含数据库连接串明文密码 | `HarnessConfig.ToJson` | 序列化后统一用 `MaskConnectionString` 脱敏，`Password=***` |
| M2 | 缺少安全响应头与 CSP | `Program.cs` | 统一添加 nosniff、DENY、no-referrer、Permissions-Policy、CSP、HSTS（HTTPS）、禁止 MIME 嗅探；关闭 Kestrel Server 头 |
| M3 | zip 解压按声明大小统计，无条目数上限，符号链接条目可落盘 | `SkillImporter.ExtractArchive` | 按实际写入字节限流、条目上限 1 万、跳过 zip 符号链接、非法路径拒绝 |
| M4 | SSE 使用无界通道，慢客户端可导致内存持续增长 | `ApprovalBroker` | 改为 8192 有界通道，满时丢弃最旧事件，避免拖垮进程 |
| M5 | HTTP 工具读取完整响应后再截断 | `WebTools` | 边读边限流，默认 2 MB 上限 |
| M6 | 文件记忆目录直接拼接会话 ID | `FileMemoryProvider` | 拒绝 `/`、`\`、`:`、`..` 等非法 ID，并校验最终目录在根目录内 |
| M7 | 前端开发依赖 3 个 npm 中危（vue-tsc/minimatch） | `frontend/package.json` | 升级 `vue-tsc` 至 `^3.4.2`，`npm audit` 归零；前端构建通过 |

补充：

- CORS 来源配置增加校验，拒绝 `*`、非法 scheme、带路径/查询/片段的来源；默认空列表表示不启用跨域。
- 登录/认证响应增加 `Cache-Control: no-store`，避免令牌被中间缓存。
- 日志参数默认经 `SensitiveDataMasker` 处理（password/token/authorization/cookie/apiKey 等），CSV 导出已有公式注入防护。

## 5. 低危与后续计划

| 编号 | 问题 | 计划 |
| --- | --- | --- |
| L1 | 登录未知用户与错误密码存在 PBKDF2 时间差，可用于用户名枚举 | 对未知用户执行固定 dummy hash 校验；需评估 CPU 放大风险 |
| L2 | 审批“早到决定”按 callId 保存，未绑定 owner | callId 由模型/服务端生成，猜测成本高；后续引入 owner+TTL 绑定 |
| L3 | MCP stdio、插件 DLL、技能脚本属于代码执行信任边界，无签名校验 | 生产只允许可信目录；后续增加插件哈希白名单 |
| L4 | 先解析 DNS 再请求，仍有 DNS rebinding 窗口 | 后续用 `SocketsHttpHandler.ConnectCallback` 校验实际连接 IP |
| L5 | 技能 git 导入允许 http 与私网地址（管理员权限） | 生产建议仅 https + 出口代理；后续加允许列表 |
| L6 | 默认监听 `0.0.0.0` 且应用本身不终止 TLS | 由反向代理终止 TLS 并限制来源；文档注明 |
| L7 | CSP 为兼容 Element Plus 允许 `style-src 'unsafe-inline'` | 后续用 nonce/hash 收紧 |
| L8 | 登录限速为进程内计数，多实例阈值放大 | 与 P1-B3 协调层一起改造 |
| L9 | HSTS 仅在应用看到 HTTPS 时发送，反代需转发协议头 | 部署清单补充 `X-Forwarded-Proto` |
| L10 | zip/技能包无恶意软件扫描 | CI 或网关接入 ClamAV 类扫描 |

## 5.1 MCP stdio 加固（本轮）

| 控制 | 实现 |
| --- | --- |
| 命令注入 | `ProcessStartInfo.ArgumentList` 分离命令与参数，不经过 shell；拒绝 `sh -c` / `cmd /c` / `powershell -Command` 包装与含换行/NUL 的 token |
| 工作目录 | `cwd` 必须存在且位于仓库根内，管理 API 与配置校验双重检查 |
| 敏感配置 | env/headers 中 `*_KEY`、`*_TOKEN`、`*_SECRET`、`*_PASSWORD`、`AUTHORIZATION` 等键 AES-GCM 加密落库；接口只回显 `******`，编辑保留占位符不覆盖原值 |
| 资源上限 | 参数最多 128 个/单个 8192 字符，env/headers 最多 64 项，stdout 单行 8 MB，工具输出 `maxOutputChars` 截断 |
| 进程释放 | 停用/删除/热重载关闭 stdin，3 秒未退出则结束进程树；共享连接引用计数归零后释放 |
| 日志安全 | 崩溃原因附带截断后的 stderr；重连仅首次/末次 WARN，避免日志放大 |

残余风险：MCP 服务器仍是部署方信任的可执行文件，应只配置可信命令；父子进程组在父进程已退出后的清理依赖 `Kill(entireProcessTree)` 的可达性。

## 6. 稳定性与并发复核

| 检查项 | 结论 |
| --- | --- |
| 空 catch / 异常吞掉 | 未发现空 catch；关键路径记录 warn/error |
| CTS 与超时 | HTTP 工具、MCP、git clone、模型调用均有超时；git clone 杀进程树 |
| 句柄释放 | `Process`、`HttpResponseMessage`、流均为 `using`；启动失败释放数据库 |
| 并发 | 审批/运行锁/后台任务有上限；SSE 通道已改为有界 |
| 幂等 | 种子 `missing-only/force`、配置写入与 token 刷新保持原语义 |
| 资源上限 | HTTP 2 MB、zip 200 MB/1 万条目、复制 1 万文件、SSE 8192 事件、日志队列有界 |

## 7. 依赖与配置基线

```bash
dotnet list AgentHarness.sln package --vulnerable --include-transitive   # 8 个项目均 0
npm audit --registry=https://registry.npmjs.org                         # 0（升级 vue-tsc 后）
```

默认配置评估：

- 数据库启用时强制登录；`HARNESS_WEB_TOKEN` 仅作为显式自动化令牌。
- JWT 密钥落盘 `.harness/jwt.key`，权限 600；初始管理员密码文件权限 600。
- CORS 默认关闭；`enableMcpDebugApi` 默认开启，生产建议关闭（低危）。
- 健康端点公开但连接串已脱敏；详细字段可按 P2-C4 收紧。

## 8. 验证记录

| 项目 | 结果 |
| --- | --- |
| 构建 | 0 警告 / 0 错误 |
| 离线自测 | 59/59 × 3 |
| 安全专项 `security-audit.sh` | 17/17 × 3 |
| 全量在线回归 | 456/456 × 3 |
| 健康探针 | 14/14 × 3 |
| 浏览器 | 登录页在 CSP 下正常渲染 |
| 依赖 | NuGet 0；npm 0（修复前 3 moderate） |

三轮合计 1461 项在线检查 + 177 项离线自测 = 1638 项，0 失败。

## 9. 剩余风险

1. 部署边界：插件 DLL、MCP 命令、技能脚本可执行任意代码，必须只从可信目录加载。
2. 多实例：登录限速、审批、运行锁仍为进程内状态。
3. SSRF：DNS rebinding、MCP/git 私网访问仍属受控风险。
4. 前端：CSP 保留 `style-src 'unsafe-inline'`；无 E2E 安全用例。
5. 未覆盖：SQL Server 实例复测、模糊测试、SAST/DAST 平台扫描。
