using System.Text.RegularExpressions;
using AgentHarness.Data;
using AgentHarness.Hosting.Configuration;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>字典类型新增/修改请求。</summary>
public sealed record DictTypeRequest(
    string? Code,
    string? Name,
    string? Description,
    bool? IsTree,
    int? Sort,
    bool? Enabled);

/// <summary>字典项新增/修改请求；parentValue 为空表示根节点。</summary>
public sealed record DictItemRequest(
    string? TypeCode,
    string? Value,
    string? Label,
    string? ParentValue,
    string? TagColor,
    int? Sort,
    bool? Enabled,
    string? Remark);

/// <summary>系统参数新增/修改请求；paramValue 为空表示保留 secret 原值。</summary>
public sealed record ParameterRequest(
    string? Key,
    string? Group,
    string? Name,
    string? ValueType,
    string? ParamValue,
    string? Description,
    bool? IsPublic,
    bool? IsEditable);

/// <summary>通用启停请求。</summary>
public sealed record EnabledRequest(bool Enabled);

/// <summary>
/// 字典与系统参数接口：
/// - /api/dicts*、/api/system/params*：登录即可读，只返回启用项/公开参数；
/// - /api/admin/dicts*、/api/admin/sys-params*：RBAC 菜单 + 按钮权限，写操作自动记录操作日志。
/// </summary>
public static class ConfigurationApi
{
    private static readonly Regex DictCodePattern = new(
        "^[a-z][a-z0-9._-]{1,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DictValuePattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._/-]{0,127}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void MapConfigurationApi(this WebApplication app, WebHostState state)
    {
        MapPublic(app, state);
        MapAdmin(app, state);
    }

    private static void MapPublic(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/dicts", async (CancellationToken cancellationToken) =>
        {
            IReadOnlyDictionary<string, DictTypeView> bundle = await state.Dicts
                .GetBundleAsync(cancellationToken)
                .ConfigureAwait(false);
            DictCacheInfo cache = state.Dicts.CacheInfo;
            return Results.Ok(new
            {
                version = cache.Version,
                types = bundle.Values
                    .OrderBy(item => item.Sort)
                    .ThenBy(item => item.Code, StringComparer.Ordinal)
                    .Select(ToDto)
                    .ToList(),
            });
        });

        app.MapGet("/api/dicts/{code}", async (string code, CancellationToken cancellationToken) =>
        {
            DictTypeView? type = await state.Dicts.GetTypeAsync(code, cancellationToken).ConfigureAwait(false);
            if (type is null)
            {
                return Results.NotFound(new { error = $"字典 '{code}' 不存在或已禁用。" });
            }

            IReadOnlyList<DictTreeNode> tree = await state.Dicts.GetTreeAsync(code, cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(new { dict = ToDto(type), tree });
        });

        app.MapGet("/api/system/params", async (CancellationToken cancellationToken) =>
        {
            IReadOnlyList<PublicParameterView> items = await state.Params
                .ListPublicAsync(cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(new
            {
                version = state.Params.CacheInfo.Version,
                items = items.Select(item => new
                {
                    key = item.Key,
                    group = item.Group,
                    name = item.Name,
                    value = item.Value,
                    valueType = item.ValueType,
                    description = item.Description,
                }).ToList(),
            });
        });

        app.MapGet("/api/system/params/{key}", async (string key, CancellationToken cancellationToken) =>
        {
            IReadOnlyList<PublicParameterView> items = await state.Params
                .ListPublicAsync(cancellationToken)
                .ConfigureAwait(false);
            PublicParameterView? item = items.FirstOrDefault(entry =>
                string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase));
            return item is null
                ? Results.NotFound(new { error = $"参数 '{key}' 不存在、未公开或为敏感值。" })
                : Results.Ok(new
                {
                    key = item.Key,
                    group = item.Group,
                    name = item.Name,
                    value = item.Value,
                    valueType = item.ValueType,
                    description = item.Description,
                });
        });
    }

    private static void MapAdmin(WebApplication app, WebHostState state)
    {
        // ---------------- 字典类型 ----------------
        app.MapGet("/api/admin/dicts/types", async (
            string? keyword,
            int? page,
            int? pageSize,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new
                {
                    enabled = false,
                    types = Array.Empty<object>(),
                    total = 0,
                    page = 1,
                    pageSize = ClampSize(pageSize),
                    cache = state.Dicts.CacheInfo,
                });
            }

            int size = ClampSize(pageSize);
            int current = Math.Max(1, page ?? 1);
            var repository = new DictionaryRepository(state.Database);
            List<DictTypeEntity> rows = await repository.ListTypesPageAsync(keyword, current, size)
                .ConfigureAwait(false);
            int total = await repository.CountTypesAsync(keyword).ConfigureAwait(false);
            Dictionary<string, int> counts = await repository.CountItemsByTypeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new
            {
                enabled = true,
                types = rows.Select(row => new
                {
                    code = row.Code,
                    name = row.Name,
                    description = row.Description,
                    isTree = row.IsTree,
                    sort = row.Sort,
                    enabled = row.Enabled,
                    isSystem = row.IsSystem,
                    itemCount = counts.TryGetValue(row.Code, out int count) ? count : 0,
                    updatedAt = row.UpdatedAt,
                }).ToList(),
                total,
                page = current,
                pageSize = size,
                cache = state.Dicts.CacheInfo,
            });
        });

        app.MapPost("/api/admin/dicts/types", async (
            DictTypeRequest request,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            string code = (request.Code ?? string.Empty).Trim().ToLowerInvariant();
            if (!DictCodePattern.IsMatch(code))
            {
                return Results.BadRequest(new { error = "字典编码需以小写字母开头，仅含小写字母、数字、点、短横线与下划线，长度 2-64。" });
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.BadRequest(new { error = "字典名称不能为空。" });
            }

            var repository = new DictionaryRepository(state.Database);
            if (await repository.TypeExistsAsync(code).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = $"字典 '{code}' 已存在。" });
            }

            var entity = new DictTypeEntity
            {
                Code = code,
                Name = request.Name.Trim(),
                Description = request.Description?.Trim(),
                IsTree = request.IsTree ?? false,
                Sort = request.Sort ?? 0,
                Enabled = request.Enabled ?? true,
                IsSystem = false,
                UpdatedAt = DateTime.UtcNow,
            };
            await repository.InsertTypeAsync(entity).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { created = true, code, cache = state.Dicts.CacheInfo });
        });

        app.MapPut("/api/admin/dicts/types/{code}", async (
            string code,
            DictTypeRequest request,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            var repository = new DictionaryRepository(state.Database);
            DictTypeEntity? entity = await repository.FindTypeAsync(code).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = $"字典 '{code}' 不存在。" });
            }

            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                entity.Name = request.Name.Trim();
            }

            if (request.Description is not null)
            {
                entity.Description = request.Description.Trim();
            }

            if (request.IsTree is not null)
            {
                entity.IsTree = request.IsTree.Value;
            }

            if (request.Sort is not null)
            {
                entity.Sort = request.Sort.Value;
            }

            if (request.Enabled is not null)
            {
                entity.Enabled = request.Enabled.Value;
            }

            await repository.UpdateTypeAsync(entity).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { updated = true, code, cache = state.Dicts.CacheInfo });
        });

        app.MapDelete("/api/admin/dicts/types/{code}", async (string code, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            var repository = new DictionaryRepository(state.Database);
            DictTypeEntity? entity = await repository.FindTypeAsync(code).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = $"字典 '{code}' 不存在。" });
            }

            if (entity.IsSystem)
            {
                return Results.BadRequest(new { error = $"字典 '{code}' 为系统内置项，不允许删除（可禁用或修改项）。" });
            }

            int items = await repository.DeleteTypeAsync(code).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { deleted = true, code, items });
        });

        app.MapPost("/api/admin/dicts/types/{code}/toggle", async (
            string code,
            EnabledRequest request,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            var repository = new DictionaryRepository(state.Database);
            DictTypeEntity? entity = await repository.FindTypeAsync(code).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = $"字典 '{code}' 不存在。" });
            }

            entity.Enabled = request.Enabled;
            await repository.UpdateTypeAsync(entity).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { code, enabled = entity.Enabled, cache = state.Dicts.CacheInfo });
        });

        // ---------------- 字典项 ----------------
        app.MapGet("/api/admin/dicts/items", async (
            string? typeCode,
            string? keyword,
            int? page,
            int? pageSize,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new
                {
                    enabled = false,
                    items = Array.Empty<object>(),
                    total = 0,
                    page = 1,
                    pageSize = ClampSize(pageSize),
                });
            }

            int size = ClampSize(pageSize);
            int current = Math.Max(1, page ?? 1);
            var repository = new DictionaryRepository(state.Database);
            List<DictItemEntity> rows = await repository
                .ListItemsPageAsync(typeCode, keyword, current, size)
                .ConfigureAwait(false);
            int total = await repository.CountItemsAsync(typeCode, keyword).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new
            {
                enabled = true,
                items = rows.Select(ToDto).ToList(),
                total,
                page = current,
                pageSize = size,
            });
        });

        app.MapPost("/api/admin/dicts/items", async (
            DictItemRequest request,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            string typeCode = (request.TypeCode ?? string.Empty).Trim().ToLowerInvariant();
            string value = (request.Value ?? string.Empty).Trim();
            string? problem = ValidateItem(typeCode, value, request.Label);
            if (problem is not null)
            {
                return Results.BadRequest(new { error = problem });
            }

            var repository = new DictionaryRepository(state.Database);
            DictTypeEntity? type = await repository.FindTypeAsync(typeCode).ConfigureAwait(false);
            if (type is null)
            {
                return Results.BadRequest(new { error = $"字典类型 '{typeCode}' 不存在。" });
            }

            if (await repository.ItemValueExistsAsync(typeCode, value).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = $"字典 '{typeCode}' 下已存在值 '{value}'。" });
            }

            (int level, string? path, string? parentError) = await ResolvePositionAsync(
                repository,
                typeCode,
                value,
                request.ParentValue).ConfigureAwait(false);
            if (parentError is not null)
            {
                return Results.BadRequest(new { error = parentError });
            }

            var entity = new DictItemEntity
            {
                TypeCode = typeCode,
                Value = value,
                Label = request.Label!.Trim(),
                ParentValue = string.IsNullOrWhiteSpace(request.ParentValue) ? null : request.ParentValue.Trim(),
                Level = level,
                Path = path,
                Sort = request.Sort ?? 0,
                TagColor = NormalizeColor(request.TagColor),
                Enabled = request.Enabled ?? true,
                IsSystem = false,
                Remark = request.Remark?.Trim(),
                UpdatedAt = DateTime.UtcNow,
            };
            await repository.InsertItemAsync(entity).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { created = true, item = ToDto(entity), cache = state.Dicts.CacheInfo });
        });

        app.MapPut("/api/admin/dicts/items/{id:int}", async (
            int id,
            DictItemRequest request,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            var repository = new DictionaryRepository(state.Database);
            DictItemEntity? entity = await repository.FindItemAsync(id).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = "字典项不存在。" });
            }

            string value = string.IsNullOrWhiteSpace(request.Value) ? entity.Value : request.Value.Trim();
            string? problem = ValidateItem(entity.TypeCode, value, request.Label ?? entity.Label);
            if (problem is not null)
            {
                return Results.BadRequest(new { error = problem });
            }

            if (!string.Equals(value, entity.Value, StringComparison.OrdinalIgnoreCase))
            {
                List<DictItemEntity> siblings = await repository.ListItemsByTypeAsync(entity.TypeCode, true)
                    .ConfigureAwait(false);
                if (siblings.Any(item => string.Equals(item.ParentValue, entity.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    return Results.BadRequest(new { error = "该字典项存在子节点，不能修改字典值；请先调整子节点。" });
                }

                if (await repository.ItemValueExistsAsync(entity.TypeCode, value, id).ConfigureAwait(false))
                {
                    return Results.Conflict(new { error = $"字典 '{entity.TypeCode}' 下已存在值 '{value}'。" });
                }
            }

            string? parentValue = request.ParentValue is null
                ? entity.ParentValue
                : (string.IsNullOrWhiteSpace(request.ParentValue) ? null : request.ParentValue.Trim());
            if (string.Equals(parentValue, value, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "父级不能指向自身。" });
            }

            (int level, string? path, string? parentError) = await ResolvePositionAsync(
                repository,
                entity.TypeCode,
                value,
                parentValue).ConfigureAwait(false);
            if (parentError is not null)
            {
                return Results.BadRequest(new { error = parentError });
            }

            entity.Value = value;
            if (!string.IsNullOrWhiteSpace(request.Label))
            {
                entity.Label = request.Label.Trim();
            }

            entity.ParentValue = parentValue;
            entity.Level = level;
            entity.Path = path;
            if (request.Sort is not null)
            {
                entity.Sort = request.Sort.Value;
            }

            if (request.Enabled is not null)
            {
                entity.Enabled = request.Enabled.Value;
            }

            entity.TagColor = request.TagColor is null ? entity.TagColor : NormalizeColor(request.TagColor);
            if (request.Remark is not null)
            {
                entity.Remark = request.Remark.Trim();
            }

            await repository.UpdateItemAsync(entity).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { updated = true, item = ToDto(entity), cache = state.Dicts.CacheInfo });
        });

        app.MapDelete("/api/admin/dicts/items/{id:int}", async (int id, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            var repository = new DictionaryRepository(state.Database);
            DictItemEntity? entity = await repository.FindItemAsync(id).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = "字典项不存在。" });
            }

            if (entity.IsSystem)
            {
                return Results.BadRequest(new { error = "系统内置字典项不允许删除（可禁用）。" });
            }

            List<DictItemEntity> siblings = await repository.ListItemsByTypeAsync(entity.TypeCode, true)
                .ConfigureAwait(false);
            if (siblings.Any(item => string.Equals(item.ParentValue, entity.Value, StringComparison.OrdinalIgnoreCase)))
            {
                return Results.BadRequest(new { error = "该字典项存在子节点，请先删除或移动子节点。" });
            }

            await repository.DeleteItemAsync(id).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { deleted = true, id });
        });

        app.MapPost("/api/admin/dicts/items/{id:int}/toggle", async (
            int id,
            EnabledRequest request,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，字典不可写。" });
            }

            var repository = new DictionaryRepository(state.Database);
            DictItemEntity? entity = await repository.FindItemAsync(id).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = "字典项不存在。" });
            }

            entity.Enabled = request.Enabled;
            await repository.UpdateItemAsync(entity).ConfigureAwait(false);
            state.Dicts.Invalidate();
            cancellationToken.ThrowIfCancellationRequested();
            return Results.Ok(new { id, enabled = entity.Enabled, cache = state.Dicts.CacheInfo });
        });

        // ---------------- 系统参数 ----------------
        app.MapGet("/api/admin/sys-params", async (
            string? group,
            string? keyword,
            int? page,
            int? pageSize,
            CancellationToken cancellationToken) =>
        {
            int size = ClampSize(pageSize);
            int current = Math.Max(1, page ?? 1);
            (IReadOnlyList<ParameterView> items, int total) = await state.Params
                .ListAsync(group, keyword, current, size, cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyList<string> groups = await state.Params.ListGroupsAsync(cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(new
            {
                enabled = state.Database is not null,
                items = items.Select(ToDto).ToList(),
                total,
                page = current,
                pageSize = size,
                groups,
                valueTypes = SystemParameterService.ValueTypes,
                cache = state.Params.CacheInfo,
            });
        });

        app.MapGet("/api/admin/sys-params/{key}", async (string key, CancellationToken cancellationToken) =>
        {
            ParameterView? item = await state.Params.FindAsync(key, cancellationToken).ConfigureAwait(false);
            return item is null
                ? Results.NotFound(new { error = $"参数 '{key}' 不存在。" })
                : Results.Ok(new { param = ToDto(item) });
        });

        app.MapPost("/api/admin/sys-params", async (
            ParameterRequest request,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            try
            {
                ParameterView item = await state.Params.CreateAsync(
                        new ParameterInput(
                            request.Key,
                            request.Group,
                            request.Name,
                            request.ValueType,
                            request.ParamValue,
                            request.Description,
                            request.IsPublic,
                            request.IsEditable),
                        ActorOf(context),
                        cancellationToken)
                    .ConfigureAwait(false);
                return Results.Ok(new { created = true, param = ToDto(item), cache = state.Params.CacheInfo });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPut("/api/admin/sys-params/{key}", async (
            string key,
            ParameterRequest request,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            try
            {
                ParameterView? item = await state.Params.UpdateAsync(
                        key,
                        new ParameterInput(
                            key,
                            request.Group,
                            request.Name,
                            request.ValueType,
                            request.ParamValue,
                            request.Description,
                            request.IsPublic,
                            request.IsEditable),
                        ActorOf(context),
                        cancellationToken)
                    .ConfigureAwait(false);
                return item is null
                    ? Results.NotFound(new { error = $"参数 '{key}' 不存在。" })
                    : Results.Ok(new { updated = true, param = ToDto(item), cache = state.Params.CacheInfo });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/api/admin/sys-params/{key}", async (string key, CancellationToken cancellationToken) =>
        {
            try
            {
                bool deleted = await state.Params.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                return deleted
                    ? Results.Ok(new { deleted = true, key })
                    : Results.NotFound(new { error = $"参数 '{key}' 不存在。" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
    }

    private static object ToDto(DictTypeView type) => new
    {
        code = type.Code,
        name = type.Name,
        description = type.Description,
        isTree = type.IsTree,
        sort = type.Sort,
        enabled = type.Enabled,
        items = type.Items.Select(ToDto).ToList(),
    };

    private static object ToDto(DictItemView item) => new
    {
        id = 0,
        typeCode = item.TypeCode,
        value = item.Value,
        label = item.Label,
        parentValue = item.ParentValue,
        level = item.Level,
        path = item.Path,
        sort = item.Sort,
        tagColor = item.TagColor,
        enabled = item.Enabled,
        isSystem = item.IsSystem,
        remark = item.Remark,
    };

    private static object ToDto(DictItemEntity item) => new
    {
        id = item.Id,
        typeCode = item.TypeCode,
        value = item.Value,
        label = item.Label,
        parentValue = item.ParentValue,
        level = item.Level,
        path = item.Path,
        sort = item.Sort,
        tagColor = item.TagColor,
        enabled = item.Enabled,
        isSystem = item.IsSystem,
        remark = item.Remark,
        updatedAt = item.UpdatedAt,
    };

    private static object ToDto(ParameterView item) => new
    {
        key = item.Key,
        group = item.Group,
        name = item.Name,
        value = item.Value,
        valueType = item.ValueType,
        description = item.Description,
        isSystem = item.IsSystem,
        isPublic = item.IsPublic,
        isEditable = item.IsEditable,
        isSecret = item.IsSecret,
        hasValue = item.HasValue,
        encrypted = item.Encrypted,
        updatedAt = item.UpdatedAt,
        updatedBy = item.UpdatedBy,
    };

    private static string? ValidateItem(string typeCode, string value, string? label)
    {
        if (!DictCodePattern.IsMatch(typeCode))
        {
            return "字典类型编码非法。";
        }

        if (!DictValuePattern.IsMatch(value))
        {
            return "字典值需以字母或数字开头，仅含字母、数字、点、下划线、短横线与斜杠，长度 1-128。";
        }

        return string.IsNullOrWhiteSpace(label) ? "字典标签不能为空。" : null;
    }

    private static string? NormalizeColor(string? color)
    {
        string value = (color ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return null;
        }

        return value.Length <= 32 ? value : value[..32];
    }

    /// <summary>计算树形层级与路径；父级必须存在且不能形成环。</summary>
    private static async Task<(int Level, string? Path, string? Error)> ResolvePositionAsync(
        DictionaryRepository repository,
        string typeCode,
        string value,
        string? parentValue)
    {
        if (string.IsNullOrWhiteSpace(parentValue))
        {
            return (1, value, null);
        }

        string parent = parentValue.Trim();
        List<DictItemEntity> items = await repository.ListItemsByTypeAsync(typeCode, true).ConfigureAwait(false);
        DictItemEntity? parentItem = items.FirstOrDefault(item =>
            string.Equals(item.Value, parent, StringComparison.OrdinalIgnoreCase));
        if (parentItem is null)
        {
            return (1, null, $"父级字典值 '{parent}' 不存在。");
        }

        if (parentItem.Level >= 16)
        {
            return (1, null, "字典层级不能超过 16 级。");
        }

        string parentPath = string.IsNullOrWhiteSpace(parentItem.Path)
            ? JoinPath(parentItem.ParentValue, parentItem.Value)
            : parentItem.Path!;
        if (parentPath.Split('/').Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            return (1, null, "父级路径包含当前值，会形成循环层级。");
        }

        return (parentItem.Level + 1, parentPath + "/" + value, null);
    }

    private static string JoinPath(string? parentValue, string value)
        => string.IsNullOrWhiteSpace(parentValue) ? value : parentValue + "/" + value;

    private static int ClampSize(int? pageSize)
        => Math.Clamp(pageSize ?? 20, 1, 100);

    private static string ActorOf(HttpContext context)
    {
        AuthPrincipal? principal = context.GetPrincipal();
        return principal is null ? "system" : principal.User.Username;
    }
}
