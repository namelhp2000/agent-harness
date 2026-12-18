namespace AgentHarness.Web;

/// <summary>列表分页参数归一化：兼容未传 page/pageSize 的旧调用。</summary>
internal static class ListPaging
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    public static bool Requested(int? page, int? pageSize) => page.HasValue || pageSize.HasValue;

    public static (int Page, int PageSize, int TotalPages) Resolve(int? page, int? pageSize, int total)
    {
        int size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        int pages = Math.Max(1, (int)Math.Ceiling(total / (double)size));
        int current = Math.Clamp(page ?? 1, 1, pages);
        return (current, size, pages);
    }

    /// <summary>只有显式传分页参数才裁剪；未传时保持返回全量，避免破坏旧调用。</summary>
    public static List<T> Slice<T>(IReadOnlyList<T> items, int? page, int? pageSize)
    {
        if (!Requested(page, pageSize)) return [.. items];
        (int current, int size, _) = Resolve(page, pageSize, items.Count);
        return [.. items.Skip((current - 1) * size).Take(size)];
    }

    public static bool Match(string? keyword, params string?[] values)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return true;
        string needle = keyword.Trim();
        return values.Any(value => !string.IsNullOrWhiteSpace(value)
            && value.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }
}
