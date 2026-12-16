namespace AgentHarness.Web;

public sealed record LoginRequest(string? Username, string? Password);

public sealed record RefreshRequest(string? RefreshToken);

public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

public sealed record CreateUserRequest(
    string? Username,
    string? DisplayName,
    string? Password,
    List<string>? RoleIds,
    bool? MustChangePassword);

public sealed record UpdateUserRequest(string? DisplayName, bool? Enabled, List<string>? RoleIds);

public sealed record ResetPasswordRequest(string? NewPassword);

public sealed record ToggleRequest(bool? Enabled);

/// <summary>角色新增/更新：MenuCodes 与 Permissions 等价，后者保留兼容旧脚本。</summary>
public sealed record RoleUpsertRequest(
    string? Name,
    string? DisplayName,
    string? Description,
    List<string>? MenuCodes,
    List<string>? Permissions,
    List<string>? ParentRoleIds = null,
    string? DataScope = null);

public sealed record RoleCopyRequest(string? Name, string? DisplayName);

/// <summary>用户级直接授权：allow 追加、deny 排除，冲突时 deny 优先。</summary>
public sealed record UserGrantRequest(List<string>? Allow, List<string>? Deny);
