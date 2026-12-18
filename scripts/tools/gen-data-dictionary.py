#!/usr/bin/env python3
"""从 SqlSugar 实体注解生成数据字典（docs/data-dictionary.md）。

实体是唯一事实来源：SugarTable/SugarColumn/SugarIndex 上的表名、字段名、
类型、可空、默认值、注释与索引都会被解析，避免文档与代码漂移。
用法：python3 scripts/tools/gen-data-dictionary.py
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
ENTITY_FILES = [
    ROOT / "src/AgentHarness.Data/Entities.cs",
    ROOT / "src/AgentHarness.Data/SecurityEntities.cs",
    ROOT / "src/AgentHarness.Data/LogEntities.cs",
    ROOT / "src/AgentHarness.Data/ConfigurationEntities.cs",
]
OUTPUT = ROOT / "docs/data-dictionary.md"

TABLE_RE = re.compile(r'\[SugarTable\("([^"]+)"(?:,\s*"([^"]*)")?')
INDEX_RE = re.compile(r'\[SugarIndex\("([^"]+)",\s*(.+?)\)\]')
PROP_RE = re.compile(r'public\s+([\w\?\.<>]+)\s+(\w+)\s*\{\s*get;\s*set;\s*\}')
ATTR_ARG_RE = re.compile(r'(\w+)\s*=\s*(?:"([^"]*)"|([^,)]+))')

COMMON_COMMENTS = {
    "Id": "主键",
    "Name": "名称",
    "Description": "描述",
    "Enabled": "是否启用",
    "CreatedAt": "创建时间（UTC）",
    "UpdatedAt": "更新时间（UTC）",
    "IsSystem": "是否系统内置",
    "UserId": "用户 ID",
    "Username": "用户名",
    "TraceId": "关联 TraceId",
    "Ip": "客户端 IP",
    "UserAgent": "客户端 User-Agent",
    "Detail": "人类可读摘要",
    "Reason": "失败原因",
    "Category": "分类",
    "Action": "动作",
    "Success": "是否成功",
    "Path": "请求路径",
    "Method": "HTTP 方法",
    "Level": "级别",
}


@dataclass
class Column:
    name: str
    clr_type: str
    db_type: str
    nullable: bool
    default: str | None
    comment: str
    primary: bool = False
    identity: bool = False
    index_labels: list[str] = field(default_factory=list)


@dataclass
class Index:
    name: str
    fields: list[tuple[str, str]]
    unique: bool


@dataclass
class Table:
    name: str
    comment: str
    columns: list[Column] = field(default_factory=list)
    indexes: list[Index] = field(default_factory=list)


def clean_comment(lines: list[str]) -> str:
    text = " ".join(
        line.strip().removeprefix("///").strip()
        for line in lines
        if line.strip().startswith("///")
    )
    text = re.sub(r"</?summary>", "", text)
    text = re.sub(r"<c>(.*?)</c>", r"\1", text)
    text = re.sub(r"<see cref=\"[^\"]*\"\s*/>", "", text)
    text = re.sub(r"\s+", " ", text).strip()
    return text


def parse_attr_args(text: str) -> dict[str, str]:
    result: dict[str, str] = {}
    for key, quoted, bare in ATTR_ARG_RE.findall(text):
        result[key] = quoted if quoted else bare.strip()
    return result


def physical_type(clr_type: str, attrs: dict[str, str]) -> str:
    if "ColumnDataType" in attrs:
        return attrs["ColumnDataType"]
    if clr_type == "string":
        return f"varchar({attrs.get('Length', '255')})"
    return {
        "int": "integer",
        "long": "bigint",
        "bool": "bit",
        "double": "real",
        "DateTime": "datetime",
        "DateTimeOffset": "datetime",
    }.get(clr_type, clr_type)


def index_purpose(name: str, unique: bool) -> str:
    prefix = "唯一约束，防止重复写入；" if unique else ""
    reasons: list[str] = []
    checks = [
        ("trace", "按 TraceId 关联异常/操作/登录日志"),
        ("_at", "按时间范围过滤、倒序展示与保留期清理"),
        ("user", "按用户过滤会话/日志/授权"),
        ("module_action", "按模块+动作过滤操作日志"),
        ("result", "按成功/失败结果过滤"),
        ("level", "按日志级别过滤"),
        ("enabled", "按启用状态过滤"),
        ("updated", "按更新时间排序/增量读取"),
        ("created", "按创建时间排序"),
        ("parent", "菜单/角色继承的父子关系查询"),
        ("type", "按节点类型过滤"),
        ("kind", "按配置种类过滤"),
        ("category", "按分类过滤"),
        ("transport", "按 MCP 传输方式过滤"),
        ("provider", "按模型提供方过滤"),
        ("model", "按模型档案关联查询"),
        ("menu", "按菜单/权限码反查授权"),
        ("role", "按角色查询关联数据"),
        ("perm", "按权限码反查角色"),
        ("expires", "过期会话清理"),
        ("refresh", "刷新令牌轮换/校验"),
        ("lastlogin", "登录活跃度查询"),
        ("tool", "按工具模式匹配审批规则"),
    ]
    for token, reason in checks:
        if token in name and reason not in reasons:
            reasons.append(reason)
    if not reasons:
        reasons.append("查询辅助索引")
    return prefix + "；".join(reasons)


def parse_file(path: Path) -> list[Table]:
    lines = path.read_text(encoding="utf-8").splitlines()
    tables: list[Table] = []
    current: Table | None = None
    i = 0
    while i < len(lines):
        line = lines[i]
        match = TABLE_RE.search(line)
        if match:
            comment_lines: list[str] = []
            back = i - 1
            while back >= 0 and lines[back].strip().startswith("///"):
                comment_lines.insert(0, lines[back])
                back -= 1
            current = Table(match.group(1), match.group(2) or clean_comment(comment_lines) or "—")
            tables.append(current)

            # 收集类级索引，直到 class 声明。
            j = i + 1
            while j < len(lines) and "class " not in lines[j]:
                index_match = INDEX_RE.search(lines[j])
                if index_match:
                    args = index_match.group(2)
                    fields = [
                        (name, sort)
                        for name, sort in re.findall(
                            r"nameof\((\w+)\),\s*OrderByType\.(\w+)", args)
                    ]
                    unique = bool(re.search(r",\s*true\s*$", args))
                    current.indexes.append(Index(index_match.group(1), fields, unique))
                j += 1
            i = j
            continue

        prop = PROP_RE.search(line)
        if prop and current is not None:
            clr_type, name = prop.group(1), prop.group(2)
            attrs: dict[str, str] = {}
            comment_lines = []
            back = i - 1
            while back >= 0:
                candidate = lines[back].strip()
                if candidate.startswith("///"):
                    comment_lines.insert(0, lines[back])
                elif candidate.startswith("[SugarColumn"):
                    attrs = parse_attr_args(candidate)
                    break
                elif candidate == "":
                    break
                else:
                    break
                back -= 1

            nullable = attrs.get("IsNullable", "").lower() == "true" or clr_type.endswith("?")
            default = attrs.get("DefaultValue")
            comment = (
                attrs.get("ColumnDescription")
                or clean_comment(comment_lines)
                or COMMON_COMMENTS.get(name)
                or "—"
            )
            column_name = attrs.get("ColumnName", name)
            nameof_match = re.match(r"nameof\((\w+)", column_name)
            if nameof_match:
                column_name = nameof_match.group(1)
            current.columns.append(Column(
                name=column_name,
                clr_type=clr_type.rstrip("?"),
                db_type=physical_type(clr_type.rstrip("?"), attrs),
                nullable=nullable,
                default=default,
                comment=comment,
                primary=attrs.get("IsPrimaryKey", "").lower() == "true",
                identity=attrs.get("IsIdentity", "").lower() == "true",
            ))
        i += 1

    for table in tables:
        for index in table.indexes:
            label = f"{index.name}（{'唯一' if index.unique else '普通'}）"
            for name, _ in index.fields:
                for column in table.columns:
                    if column.name == name and label not in column.index_labels:
                        column.index_labels.append(label)
    return tables


def escape(value: str) -> str:
    return value.replace("|", "\\|").replace("\n", " ")


def render(tables: list[Table]) -> str:
    total_fields = sum(len(table.columns) for table in tables)
    total_indexes = sum(len(table.indexes) for table in tables)
    out: list[str] = [
        "# 数据字典（SqlSugar CodeFirst）",
        "",
        "> 本文件由 `python3 scripts/tools/gen-data-dictionary.py` 从实体注解生成，请勿手工编辑。",
        "> 实体是唯一事实来源；新增/调整字段或索引后重新生成本文件即可。",
        "",
        f"- 表数量：**{len(tables)}**",
        f"- 字段数量：**{total_fields}**",
        f"- 索引数量：**{total_indexes}**（含唯一约束）",
        "- 数据库类型以 SQLite / MySQL / PostgreSQL / SQL Server 的公共类型为准；"
        "`varchar(n)`、`TEXT`、`integer`、`bigint`、`bit`、`real`、`datetime` 由各 provider 自行映射。",
        "  SQL Server 下字符串列为 `nvarchar(n)`，`TEXT` 列由启动时的 `ApplySqlServerTextCompatibility()` 升级为 `nvarchar(max)`；",
        "  默认值在 SQL Server 建表前会剥掉一层单引号，避免生成 `DEFAULT ''default''`。",
        "- 时间字段统一存 UTC；`默认值`列中的 `—（应用写入）` 表示无 DDL 默认值，由仓储写入当前时间。",
        "",
        "## 表清单",
        "",
        "| 表名 | 表注释 | 字段数 | 索引数 |",
        "| --- | --- | ---: | ---: |",
    ]
    for table in tables:
        out.append(
            f"| `{table.name}` | {escape(table.comment)} | {len(table.columns)} | {len(table.indexes)} |"
        )

    for table in tables:
        out += [
            "",
            f"## `{table.name}`",
            "",
            f"**表注释：** {escape(table.comment)}",
            "",
        ]
        if table.indexes:
            out += [
                "**索引**",
                "",
                "| 索引名 | 类型 | 字段 | 用途 |",
                "| --- | --- | --- | --- |",
            ]
            for index in table.indexes:
                fields = ", ".join(f"`{name}` {sort}" for name, sort in index.fields)
                out.append(
                    f"| `{index.name}` | {'唯一' if index.unique else '普通'} | {fields} | "
                    f"{escape(index_purpose(index.name, index.unique))} |"
                )
            out.append("")
        else:
            out += ["**索引：** 无（主键除外）", ""]

        out += [
            "**字段**",
            "",
            "| 字段 | 类型 | 可空 | 默认值 | 键 | 注释 | 索引 |",
            "| --- | --- | --- | --- | --- | --- | --- |",
        ]
        for column in table.columns:
            key = "PK" if column.primary else ""
            if column.identity:
                key = (key + " / 自增").strip(" /")
            default = column.default if column.default is not None else (
                "—（应用写入）" if column.clr_type in ("DateTime", "DateTimeOffset") else "—"
            )
            out.append(
                f"| `{column.name}` | {escape(column.db_type)} | {'是' if column.nullable else '否'} | "
                f"{escape(default)} | {key or '—'} | {escape(column.comment)} | "
                f"{escape('<br>'.join(column.index_labels)) if column.index_labels else '—'} |"
            )

    out += [
        "",
        "## 升级兼容说明",
        "",
        "1. 新库按实体创建 `NOT NULL + DEFAULT`；已有库通过 `CodeFirst.InitTables` 只增列/建索引，"
        "不会重建表，历史行数据保留。",
        "2. 历史上由 `ALTER TABLE ADD COLUMN` 增加的列（v5 菜单/角色启用标记、v6 用户锁定与数据范围、"
        "v7 `IsSystem`、v8 审计 `Reason/UserAgent/TraceId`）在已有库中物理上仍为可空且无 DDL 默认值；"
        "应用写入时始终赋非空值，回填逻辑已保证存量行为非空。新库则与实体一致为非空 + 默认值。",
        "3. 唯一索引只加在业务上确定唯一的组合上（用户名、角色名、用户-角色、角色-权限、角色-菜单、"
        "用户-菜单、角色继承、刷新令牌摘要）；菜单路由允许自定义重复，因此不建唯一索引。",
        "4. 索引使用 `IF NOT EXISTS` 语义创建，重复启动幂等；不会删除已有自定义索引。",
        "",
    ]
    return "\n".join(out)


def main() -> None:
    tables: list[Table] = []
    for path in ENTITY_FILES:
        tables.extend(parse_file(path))
    OUTPUT.write_text(render(tables), encoding="utf-8")
    print(f"generated {OUTPUT} with {len(tables)} tables")


if __name__ == "__main__":
    main()
