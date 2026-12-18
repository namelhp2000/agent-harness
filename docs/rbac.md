# 登录与 RBAC 权限体系（菜单驱动）

本项目的权限体系在“用户-角色-权限码”之上，补齐了**后端下发菜单树 + 前端动态路由/侧边栏 + 按钮级权限**：
菜单表 `ah_menus` 与角色菜单关联 `ah_role_menus` 是授权事实来源，页面码决定“能否进入页面”，
按钮码决定“能否执行操作”，后端接口与前端按钮使用**同一套码**。v5 起菜单可在界面增删改/排序/显隐/启停，
并新增 `ah_user_menus` 用户级 allow/deny 直接授权（优先级 deny > allow > 角色）。

v6 对照若依、vue-element-admin、Casbin、ASP.NET Core Identity 做了一次全链路差距分析，并补齐了适合当前
单租户架构的能力：**刷新令牌与登录会话、会话列表/登出全部、持久化失败锁定、密码历史、认证与权限变更审计、
角色继承、会话数据范围（all/self）、接口默认拒绝**。字段级权限与多租户评估结论见第 8、9 节。

## 1. 借鉴点

| 来源 | 借鉴内容 | 本项目实现 |
| --- | --- | --- |
| 若依 RuoYi | `sys_menu` + `sys_role_menu`：目录/菜单/按钮三级，角色勾选菜单树；页面码与按钮码分离，读接口用 `*:view`、写接口用 `*:add/edit/remove` | `MenuCatalog` → `ah_menus` / `ah_role_menus`；`*.view` 读码 + `*.create/edit/delete/toggle/default/import` 操作码 |
| vue-element-admin | `asyncRoutes` 由权限过滤后动态生成路由与侧边栏；按钮用 `v-permission` 控制显隐 | `router.ts` 由 `menuTree` 生成 Hash 路由表；`PermissionButton` 统一封装按钮禁用 + 提示 |
| ASP.NET Core Identity | PBKDF2 加盐哈希、`SecurityStamp` 轮换使旧令牌失效、首次登录/重置后强制改密、失败锁定、密码历史 | `PasswordHasher` + `UserEntity.SecurityStamp` + `MustChangePassword` + `FailedCount/LockoutUntil` + `ah_password_history` |
| ASP.NET Core Policy 授权 | 接口只声明所需能力，角色只是能力的集合；未匹配策略默认拒绝 | `RbacMiddleware.RequiredPermission(method, path)` 返回“任一满足”的权限码集合，未登记路径直接 403 |
| Casbin | RBAC with role hierarchy（`g` 规则）与资源/动作模型 | `ah_role_parents` 多级继承 + 递归合并启用父角色菜单，带环检测 |
| 若依数据范围 | 角色 `data_scope`（全部/本人/部门…），Mapper 自动拼 SQL 条件 | 角色 `DataScope=all/self`；会话列表与单会话读写按 owner 过滤，自动化令牌视为 all |
| OAuth2 / JWT 最佳实践 | 短生命周期访问令牌 + 可轮换刷新令牌 + 会话撤销 | HS256 访问令牌（含 `sid`）+ 服务端只存摘要的刷新令牌（14 天、每次刷新轮换）+ `ah_auth_sessions` |
| 安全审计 | 登录/失败/锁定/登出/改密与权限变更留痕 | `ah_auth_audit` 统一记录 auth / permission 两类事件，`system.audit` 权限可查 |

与若依的差异：不引入完整 vue-router 与后端组件路径下发，前端用轻量 Hash 路由表按页面节点的
`route` 生成；页面节点由后端菜单树决定，未授权路径压根不在路由表里。

## 2. 菜单与权限模型

### 2.1 数据结构

| 表 | 关键字段 | 说明 |
| --- | --- | --- |
| `ah_menus` | Code(主键) / Name / Type / ParentCode / Route / Component / Icon / Sort / Description / Visible / Enabled / IsSystem | 目录 `directory`、页面 `page`、按钮 `button` 三级；**数据库是权威来源**，代码中的 `MenuCatalog` 只在启动时补种缺失的系统节点（`IsSystem=1`），不覆盖改名/排序/显隐等人工调整，也不删除节点 |
| `ah_role_menus` | RoleId / MenuCode | 角色被授予的页面与按钮码；授权事实来源 |
| `ah_user_menus` | UserId / MenuCode / Effect(allow/deny) | v5 用户级直接授权：在角色之外追加或排除单个菜单/按钮 |
| `ah_role_permissions` | RoleId / PermissionCode | v3 旧表，写入时与 `ah_role_menus` 同步，供外部脚本兼容读取 |
| `ah_roles` | … / Enabled / DataScope | 角色可启用/禁用；禁用后该角色的全部授权立即失效（内置 `admin` 不可禁用）；`DataScope=all/self` 控制会话可见范围 |
| `ah_role_parents` | RoleId / ParentRoleId | v6 角色继承：递归合并启用父角色的菜单/按钮，禁止自继承与环 |
| `ah_users` / `ah_user_roles` | FailedCount / LockoutUntil / PasswordChangedAt | 账号、用户-角色（可多角色）、持久化失败锁定与改密时间 |
| `ah_auth_sessions` | Id(sid) / UserId / RefreshTokenHash / ExpiresAt / RevokedAt / Ip / UserAgent | 一次登录一行；访问令牌 `sid` 指向它，刷新令牌只存 SHA-256 摘要 |
| `ah_password_history` | UserId / PasswordHash / Salt / Iterations | 最近 5 条密码哈希，改密/重置时禁止复用最近 3 次 |
| `ah_auth_audit` | At / Category(auth/permission) / Action / Success / UserId / ActorId / Target / Detail / Ip | 认证事件与权限变更审计 |

Schema 版本 **6**（v4→v5 新增菜单 `Visible/Enabled/IsSystem`、角色 `Enabled` 与用户级授权表；v5→v6 新增
`ah_role_parents`、`ah_auth_sessions`、`ah_auth_audit`、`ah_password_history`，用户增加失败计数/锁定/改密时间，
角色增加 `DataScope`；旧行回填为无锁定、`DataScope=all`，历史会话 owner 为空）。启动时：
1. `MenuRepository.SeedAsync` 只补种 `MenuCatalog` 中缺失的节点，已有菜单保持数据库中的值（菜单管理页面的修改不会被启动覆盖）。
2. 内置角色 `admin` 自动补齐新增菜单与按钮；`operator` / `viewer` 在升级时只补授 `home` 首页，其余授权保持数据库现状。
3. 既有自定义角色若没有 `ah_role_menus` 记录，按旧版权限码（`menu.chat`、`agents.manage`…）自动迁移。

### 2.2 菜单树

```
home                 页面  /home                  Grid（登录默认落地页）
chat                 页面  /chat                  ChatDotRound
├─ chat.use          按钮  使用对话
├─ chat.approve      按钮  处理审批
├─ approval.mode     按钮  切换审批模式
└─ approval.rules    按钮  维护审批规则
config               目录
├─ config.agents     页面  /config/agents         Cpu
│  ├─ agents.view    按钮  查看智能体（读接口）
│  └─ agents.create / edit / delete / toggle / default
├─ config.models     页面  /config/models         Coin
├─ config.tools      页面  /config/tools          Tools
├─ config.mcp        页面  /config/mcp            Connection（含 mcp.debug）
├─ config.skills     页面  /config/skills         MagicStick（含 import / browse）
├─ config.dicts      页面  /config/dicts          Collection（dicts.view/create/edit/delete/toggle）
└─ config.params     页面  /config/params         SetUp（params.view/create/edit/delete）
system               目录
├─ system.users      页面  /system/users          User（users.view/create/edit/reset/toggle/grant）
├─ system.menus      页面  /system/menus          Menu（menus.view/create/edit/delete）
├─ system.roles      页面  /system/roles          UserFilled（roles.view/create/edit/delete/copy/toggle）
└─ system.maintenance 页面 /system/maintenance    Monitor
   ├─ system.database / system.database.probe
   ├─ system.reseed / system.reload
   └─ system.audit    按钮  查看安全审计
system.logs          页面  /system/logs           Document（logs.view/export/clean）
system.notices       页面  /system/notices        Bell（notices.view/create/edit/delete）
profile              页面  /profile               User
```

共 2 个目录、16 个页面、71 个按钮码（合计 89 个节点）。

### 2.3 授权规则（v6）

- **有效权限 =（启用角色及其继承的启用父角色的菜单 ∪ 用户 allow）− 用户 deny**，随后自动补齐祖先节点并按启用状态过滤。
- **角色继承**：`ah_role_parents` 支持多级继承；只合并“启用”父角色，禁用父角色会连同其父链一起失效；保存时检测自继承与环，删除角色时若仍被其他角色继承返回 409。
- **数据范围**：角色 `DataScope=all` 可见全部会话，`self` 仅本人创建的会话；用户多个角色取最大范围（任一 all 即 all），自动化令牌固定 all。
- **优先级：deny > allow > 角色**。同一菜单同时出现在 allow 与 deny 时以 deny 为准；deny 命中目录/页面时连同子孙一起失效。
- **角色启用**：禁用角色等价于该角色未被分配，权限立即失效；内置 `admin` 角色禁止禁用。
- **菜单启用/禁用**：`Enabled=false` 的节点及其子孙从菜单树、路由与权限中一并移除；
  `Visible=false` 只从侧边栏隐藏，路由仍然有效（适合“隐藏页/详情页”）。
- **页面码**负责导航与读取接口，**按钮码**与操作一一对应（`system.maintenance` 读取用 `system.database`，对话页用 `chat.use`，审计查询用 `system.audit`）。
- **祖先自动补齐**：授予任意子节点时自动补齐父页面与目录；**能操作必能查看**：授予按钮时补同页面的读取码。
- **自定义节点可参与授权**：菜单管理页面新建的目录/页面/按钮同样走“数据库 → 角色/用户授权 → 有效权限”，不要求预先登记在代码目录中。
- **内置角色**：`admin` 全部 89 个节点；`operator` 54 个（对话 + 配置七个页面及全部按钮 + 工作台 + 个人中心，无系统管理，日志中心仅 admin）；
  `viewer` 20 个（对话、工作台、七个配置页面与读码、技能文件浏览、个人中心）。
- 权限码未登记在菜单表中时，角色或用户授权保存返回 400（避免拼写漂移）。
- **默认拒绝**：`RbacMiddleware` 对未登记权限码的 `/api/*` 路径直接返回 403 `unmapped_endpoint`，只放行公开的 `/api/auth/login`、`/api/auth/refresh` 与 `/api/health`；`/api/auth/*` 其余接口要求已登录但不要求额外权限码；`/api/notifications*` 同样只需登录，但仓储只返回当前用户的可见通知与已读状态。

### 2.4 菜单管理约束与删除保护

- 权限码 `Code` 是稳定主键：1-64 位小写字母开头，仅含小写字母、数字、`.`、`_`、`-`，创建后不可修改。
- 结构约束：目录只能位于根级；页面只能挂在目录下（也允许根级页面，如 `/chat`、`/profile`）；
  按钮必须挂在页面下；菜单类型创建后不可修改，避免破坏层级与授权语义。
- 页面必须配置 `/` 开头的路由与受支持的组件（`home`/`chat`/`config`/`users`/`menus`/`roles`/`maintenance`/`logs`/`notices`/`profile`），路由不可重复。
- 删除保护：系统内置节点（`IsSystem=1`）、仍有子节点、仍被 `ah_role_menus` 或 `ah_user_menus` 引用时均返回 **409**，
  并提示先禁用/隐藏或解除引用；只有“自定义 + 无子节点 + 无引用”的节点可以删除。
- 排序取 `Sort` 升序，同级可用上移/下移交换；菜单变更后前端 `refreshMe()` 重建路由与侧边栏，
  后端每次请求实时计算有效权限，因此同一令牌无需重新登录即可生效。

## 3. 后端鉴权映射

`RbacMiddleware` 在认证之后按“方法 + 路径”解析 `PermissionRequirement`（**任一码满足**即可）：

| 接口 | 读取 | 写入 |
| --- | --- | --- |
| `/api/auth/login`、`/api/auth/refresh` | 公开（凭据/刷新令牌） | — |
| `/api/auth/me`、`/logout`、`/change-password`、`/api/auth/sessions*` | 仅需登录（可查看/撤销自己的会话） | 仅需登录 |
| `/api/agents`、`/api/meta` | `chat.use` 或任一 `*.view` | — |
| `/api/chat`、`/api/sessions` | `chat.use` | `chat.use` |
| `/api/approvals` | `chat.use` | `chat.approve` |
| `/api/approval-mode` | — | `approval.mode` |
| `/api/approval-rules` | `approval.rules` | `approval.rules` |
| `/api/skills/*`（树/文件） | `skills.browse` | — |
| `/api/mcp/*`（调试） | `mcp.debug` | `mcp.debug` |
| `/api/config` | 任一 `*.view` | — |
| `/api/admin/agents` | `agents.view` | `agents.create/edit/delete`、`POST /{id}/toggle`→`agents.toggle`、`POST /{id}/default`→`agents.default` |
| `/api/admin/models` | `models.view` | 同上（`models.*`） |
| `/api/admin/tools` | `tools.view` | `tools.create/edit/delete/toggle` |
| `/api/admin/mcp-servers` | `mcp.view` | `mcp.create/edit/delete/toggle` |
| `/api/admin/skills`、`/api/admin/skills/toggle/{name}` | `skills.view` | `skills.create/edit/delete/toggle`、`/import/*`→`skills.import` |
| `/api/dicts*` | 仅需登录（只返回启用中的字典） | — |
| `/api/system/params*` | 仅需登录（只返回 `isPublic` 且非 secret 的参数） | — |
| `/api/admin/dicts*` | `dicts.view` | `dicts.create/edit/delete`、`*/toggle`→`dicts.toggle` |
| `/api/admin/sys-params*` | `params.view` | `params.create/edit/delete` |
| `/api/admin/users` | `users.view`（含 `GET /{id}/effective`、`GET /{id}/grants`） | `users.create/edit/reset`、`POST /{id}/toggle`→`users.toggle`、`PUT /{id}/grants`→`users.grant` |
| `/api/admin/roles` | `roles.view` | `roles.create/edit/delete`、`POST /{id}/copy`→`roles.copy`、`POST /{id}/toggle`→`roles.toggle` |
| `/api/admin/menus` | `roles.view` 或 `menus.view` | `POST`→`menus.create`、`PUT /{code}`→`menus.edit`、`DELETE /{code}`→`menus.delete` |
| `/api/admin/database` | `system.database` | `/transaction-probe`→`system.database.probe`、`/reseed*`→`system.reseed` |
| `/api/admin/seed*` | `system.reseed` | 种子状态查询与重新种子（force 需 `confirmText=RESEED`） |
| `/api/admin/audit` | `system.audit` | — |
| `/api/admin/logs/*` | `logs.view` | `/export`→`logs.export`、`/cleanup` 与 `/probe`→`logs.clean` |
| `/api/notifications*` | 仅需登录（只返回当前用户通知与已读状态） | 仅需登录（单条/全部已读） |
| `/api/admin/notifications` | `notices.view` | `POST`→`notices.create`、`PUT`/`publish`/`unpublish`→`notices.edit`、`DELETE`→`notices.delete` |
| `/api/admin/reload` | — | `system.reload` |
| 其它未登记的 `/api/*` | **默认拒绝**：403 `unmapped_endpoint` | 同左 |

未登录/令牌失效返回 401，权限不足返回 403，响应体带 `code`（`unauthorized` / `forbidden` /
`password_change_required` / `unmapped_endpoint`）与所需 `permission`。
刷新令牌接口不依赖访问令牌，但要求请求体中的刷新令牌与 `ah_auth_sessions` 中的摘要匹配且会话未撤销/未过期。

## 4. 前端实现

- `auth.ts`：登录/`me`/刷新后保存 `permissions`、`menus`（扁平码）与 `menuTree`（树）；`can(code)` 判断权限，
  `pageNodes()` 提供页面节点；`dataScope` 同步到前端用于展示。
- `token.ts` / `api.ts`：本地保存访问令牌、刷新令牌与当前 `sid`；任意请求 401 时**只发起一次**刷新并重放原请求，
  刷新失败才清理令牌并回到登录页；刷新成功后广播 `harness:token` 同步用户权限。
- `router.ts`：`buildRoutes()` 遍历 `menuTree` 的目录/页面节点生成 `{ path, page, group }` 路由表；
  `resolveRoute(hash)` 未命中即视为无权限，`firstRoute()` 决定默认落地页（admin 为对话，纯配置角色为配置页）。
- `App.vue`：左侧 `menu-rail` 递归渲染目录与页面（按钮不进入导航）；页面区域按 `page.component`
  渲染 `config` / `users` / `menus` / `roles` / `maintenance` / `profile` / 对话工作台；Hash 变化触发守卫。
- `PermissionButton.vue`：统一封装按钮级权限——无权限时禁用并通过 tooltip 告知所需权限码；
  配置中心的每个新增/编辑/删除/启停/默认/导入/保存按钮都使用它。
- `ConfigCenter.vue`：页签按 `config.<tab>` + `<tab>.view` 过滤；保存按钮按“新增/编辑”切换
  `*.create` / `*.edit`；启停调用独立 `/toggle` 接口；无任何写权限时显示只读提示。
- `RoleAdmin.vue`：`el-tree` 父子联动 + 半选，全选/清空/展开/折叠/过滤，已选计数；
  角色复制、权限预览（页面/按钮数量、继承来源、数据范围、授权码清单）、启用/禁用开关（admin 角色禁改）；
  新增「继承角色」多选与「数据范围」选择；权限树直接读取 `/api/admin/menus`。
- `MenuAdmin.vue`（v5 新增）：树形表格展示目录/页面/按钮，支持新增、编辑、删除、同级上移/下移、
  图标、路由、组件、权限码、显示/隐藏、启用/禁用；表单按类型联动父节点与路由/组件校验；
  系统节点、有子节点或被引用时后端返回 409，前端直接提示原因。
- `UserAdmin.vue` / `SystemView.vue`：用户建号/编辑/重置/启停、**有效权限树**、**用户级 allow/deny 双树授权**、
  账号锁定/数据范围标记；系统维护页新增**安全审计**面板（按类别/动作过滤，展示时间、结果、用户、操作者、详情、来源）。
- `ProfileView.vue`：个人中心新增**登录会话**列表（本机标记、来源 IP、客户端、最近活跃、到期），
  支持撤销单个会话与「登出全部设备」；改密后自动刷新会话列表。

## 5. 认证与会话（v6）

1. 首次启动创建 `admin`（`HARNESS_ADMIN_PASSWORD` 或随机写入 `.harness/initial-admin-password.txt`），强制首次改密。
2. **登录**：校验 PBKDF2 哈希；成功清零失败计数、记录 `LastLoginAt`，创建 `ah_auth_sessions` 行并签发含 `sid` 的访问令牌与刷新令牌
   （刷新令牌明文只返回一次，服务端存 SHA-256 摘要）。失败累加 `FailedCount`，连续 5 次锁定 15 分钟（返回 429 + `Retry-After`）。
   未知用户名仍保留“用户名 + IP、5 分钟 5 次”的进程内限速，避免撞库探测。
3. **刷新**：`POST /api/auth/refresh` 校验 `sid.secret` 摘要与会话状态，每次刷新轮换 secret 并顺延 14 天；
   旧刷新令牌立即失效（重放返回 401）。前端 401 自动刷新一次并重放原请求。
4. **会话管理**：`GET /api/auth/sessions` 返回当前用户活跃会话（本机标记）；`DELETE /api/auth/sessions/{id}` 撤销单个，
   `DELETE /api/auth/sessions` 登出全部；被撤销会话的访问令牌（同一 `sid`）与刷新令牌立即失效。
5. **改密/重置**：新密码需满足密码策略且不得与当前或最近 3 次密码相同；改密轮换 `SecurityStamp`、撤销全部旧会话并为当前设备创建新会话；
   管理员重置同样撤销该用户全部会话并置 `MustChangePassword=true`。
6. **审计**：登录成功/失败/锁定/限速、刷新成功/失败、登出/登出全部、会话撤销、改密/重置，以及角色/菜单/用户授权变更，
   统一写入 `ah_auth_audit`；`GET /api/admin/audit` 需要 `system.audit` 权限。
7. JWT HS256，默认 8 小时（`HARNESS_JWT_HOURS`）；`HARNESS_WEB_TOKEN` 保留为自动化令牌（拥有全部权限、跳过强制改密与数据范围），
   CI 脚本与旧回归不受影响。

## 6. 测试记录（v6 本轮）

| 轮次 | 范围 | 结果 |
| --- | --- | --- |
| 第一轮 | `dotnet build`（0 警告 0 错误）+ 前端 `vue-tsc + vite build` | 通过 |
| 第一轮 | `scripts/audit/security-gap-test.sh`：刷新令牌/轮换/重放、会话列表/撤销/登出全部、持久化锁定与解锁、密码历史、角色继承与环检测、数据范围（跨用户读/改 403）、审计查询与越权、默认拒绝 | **55/55 通过** |
| 第一轮 | `scripts/audit/permission-consistency.sh`：菜单目录 ↔ RBAC 映射 ↔ 前端权限码 ↔ 数据库菜单 ↔ 路由覆盖 + 在线默认拒绝 | **6/6 通过** |
| 第二轮 | `scripts/audit/menu-admin-test.sh`：菜单新增/编辑/排序/显隐/启停、非法输入、删除保护、角色与用户授权联动 | **45/45 通过** |
| 第二轮 | `scripts/audit/rbac-menu-matrix.sh`：admin/operator/viewer/custom × 30 个接口的 ALLOW/DENY 矩阵 | **30/30 通过** |
| 第二轮 | `scripts/audit/config-matrix-test.sh`：5 类角色 × 菜单下发 / 页签 / 增删改 / 启停 / 默认 / 导入 / 审批 / 重载 / 复制 / 预览 | **175/175 通过** |
| 第三轮 | `scripts/audit/auth-flow.sh`（独立临时库）：登录 / 限速 / 强制改密 / 登出撤销 / 重置失效 / 自我保护 | **29/29 通过** |
| 第三轮 | `scripts/audit/legacy-regression.sh`（5181 自动化令牌）：SSE 对话、会话、技能、模型、MCP、配置、插件、数据库、审批、日志、schema≥v5 | **31/31 通过** |
| 第三轮 | 浏览器：系统维护「安全审计」面板（76 行审计）、角色管理「继承角色/数据范围/继承列」、登录会话与预览标签 | **通过** |

## 7. 仍存在的限制

- 菜单/角色/用户授权变更在后端**下一次请求**即生效，但已打开的其他浏览器标签页需要刷新（或触发 `refreshMe()`）才能看到新侧边栏；没有 WebSocket 实时推送。
- 菜单管理只能新增“结构”，新页面必须复用已有组件（`config` / `users` / `menus` / `roles` / `maintenance` / `profile` / `chat`），
  不能通过界面上传新的 Vue 组件；“新增页面”改变的是路由、菜单与权限，不是界面代码。
- 删除仅支持自定义且无引用的节点，硬删除后不可恢复；系统节点只能禁用/隐藏（可随时恢复）。
- `Visible=false` 只影响侧边栏，直接输入 URL 仍可访问该页面；如需完全阻断请使用 `Enabled=false` 或撤销授权。
- 读取接口以页面为单位授权（`*.view`），`/api/config` 快照会返回全部页面配置，
  因此只授单个 `*.view` 的自定义角色也能看到快照中的其他配置段；需要更细粒度时可按页面拆分快照。
- 用户级 `allow` 会自动补齐祖先与同页面读取码，`deny` 原样保存并向下剪枝；暂不支持按时间/条件的临时授权。
- 未知用户名的登录限速仍在进程内；多实例部署时需要改为共享存储（已知账号的失败锁定、会话与审计已落库）。
- 刷新令牌有效期内每次刷新都会轮换并顺延 14 天，没有“绝对上限”；高安全场景可增加固定过期上限并缩短刷新周期。
- 数据范围目前只有 `all/self` 两档，适用于“会话”这一当前唯一有归属的数据；没有部门/组织维度。
- 会话归属校验已覆盖全部会话入口：列表、详情、改名、删除、插话以及 `/api/chat` 写入；`self` 用户向他人会话发消息返回 403。
- 待审批列表与审批回执按会话 owner 隔离（`all` 数据范围与自动化令牌可见全部），避免跨用户看到工具参数或代替他人批准。
- 审批模式（readonly/all/deny）与审批规则仍是全局设置，拥有 `approval.mode` / `approval.rules` 的用户会影响所有会话；单租户下按设计保留。
- 未提供用户删除、批量导入、MFA、SSO、LDAP/OIDC 对接。
- 自动化令牌是“超级令牌”，泄露等同管理员；生产环境应仅注入 CI 并配合网络隔离。
- 前端为轻量 Hash 路由，不支持深链接的服务端渲染；静态资源由 SPA 回退统一处理。

## 8. 开源权限系统对照与差距结论

| 能力 | 开源参考 | 本轮前状态 | 本轮处理 | 结论 |
| --- | --- | --- | --- | --- |
| 刷新令牌 | ASP.NET Core Identity / OAuth2 | 无，仅 8 小时访问令牌 | 新增刷新令牌（14 天、每次轮换、只存摘要）与前端 401 自动刷新 | ✅ 已实现 |
| 会话列表 / 登出全部 | Identity / 若依在线用户 | 无 owner，会话列表是业务会话而非登录会话 | `ah_auth_sessions` + `/api/auth/sessions` + 单撤销/全部撤销 | ✅ 已实现 |
| 密码策略 | Identity PasswordOptions | 已有长度/大小写/数字/特殊字符策略 | 保持并补密码历史（禁复用最近 3 次） | ✅ 已实现 |
| 失败锁定 | Identity Lockout | 仅进程内限速 | 用户级 `FailedCount/LockoutUntil` 持久化，5 次/15 分钟，成功清零 | ✅ 已实现 |
| 认证审计 | Identity / 若依登录日志 | 仅运行日志 | `ah_auth_audit` 统一记录认证与权限变更，管理页可查 | ✅ 已实现 |
| 角色继承 | Casbin role hierarchy | 无 | `ah_role_parents` 多级继承 + 环检测 + 预览显示继承来源 | ✅ 已实现 |
| 数据范围 / 行级权限 | 若依 `data_scope` | 无，所有登录用户共享会话 | 角色 `DataScope=all/self`，会话按 owner 过滤，越权读写 403；`/api/chat` 与审批列表/回执同样校验归属 | ✅ 已实现（限会话域） |
| 字段级权限 | 若依/自定义注解 | 无 | 当前无 PII/敏感业务字段，暂不引入；方案见 9.1 | ⏸ 评估为暂不适用 |
| 菜单/按钮一致性 | 若依 `sys_menu`、vue-element-admin | 已有，但缺静态校验 | 新增 `permission-consistency.sh` 做代码↔DB↔前端↔路由交叉检查 | ✅ 已补强 |
| 接口鉴权覆盖率 | ASP.NET Core Policy 默认拒绝 | 未识别路径返回 null（仅需登录） | 默认拒绝 + 白名单 `/api/auth/*`、`/api/health` + 路由覆盖检查 | ✅ 已实现 |
| 权限变更审计 | 若依操作日志 | 无 | 角色/菜单/用户授权/启停/重置统一写入 `ah_auth_audit` | ✅ 已实现 |
| 多租户 | 若依 tenant / ABP | 无 | 当前单租户，不引入；改造建议见 9.2 | ⏸ 评估为暂不适用 |

## 9. 字段级权限与多租户评估

### 9.1 字段级权限：暂不适用

当前系统的业务数据只有智能体配置、工具/MCP/技能配置、对话会话与审批记录，没有“同一实体对不同角色隐藏不同字段”的
明确诉求（例如员工薪资、客户手机号）。此时引入字段级 ACL 会增加 DTO 投影、序列化过滤与前端表单联动复杂度，收益不足。
后续如出现敏感字段，建议按以下顺序落地：

1. 在菜单/按钮码之外增加 `field.<entity>.<field>` 权限码，仍由 `ah_menus` 的 `button` 节点承载与授权。
2. 服务端 DTO 投影层按 `can(field.*)` 决定是否赋值（**不是**返回后由前端隐藏），确保 API 不泄露。
3. 列表/详情/导出共用同一投影器；写接口对未授权字段返回 400，避免“看不到但能改”。
4. 审计记录字段级变更（旧值/新值脱敏），并补充“字段权限 × 角色”矩阵测试。

### 9.2 多租户：暂不适用

当前部署面向单团队/单环境，账号、菜单、会话、审计共享一套库；引入 `tenant_id` 会波及所有表、仓储、JWT、缓存与
会话隔离，属于架构级改造。若未来需要 SaaS 多租户，建议：

1. 所有业务表增加 `TenantId`，仓储默认过滤；SQLite 可用 `tenant_id` 复合索引，PostgreSQL 可评估 RLS。
2. JWT 增加 `tenant` claim，登录时校验用户所属租户；`SecurityStamp`、会话、审计、密码历史均按租户隔离。
3. 菜单/角色支持“平台模板 + 租户覆盖”，内置角色按租户初始化；权限码保持全局唯一。
4. 自动化令牌绑定租户与最小权限，禁止跨租户查询；为跨租户运维提供独立的平台管理员身份。
5. 增加租户隔离测试矩阵（同租户允许、跨租户 403/404、审计不可跨租户读取）。
