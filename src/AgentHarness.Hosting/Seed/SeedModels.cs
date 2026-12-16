using System.Text.Json.Serialization;

namespace AgentHarness.Hosting.Seed;

/// <summary>种子执行模式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SeedMode>))]
public enum SeedMode
{
    /// <summary>只补缺失项，不修改已有行。</summary>
    MissingOnly,

    /// <summary>把系统内置项重置为基线；用户新增项保留。</summary>
    Force,
}

/// <summary>单个类别的种子结果。</summary>
public sealed class SeedCategoryResult
{
    public required string Name { get; init; }

    public int Inserted { get; set; }

    public int Updated { get; set; }

    public int Skipped { get; set; }

    public int Deleted { get; set; }

    public int MarkedSystem { get; set; }

    public List<string> Messages { get; } = [];
}

/// <summary>一次种子执行的完整结果，可持久化到 ah_meta(seed.lastReport) 供查询。</summary>
public sealed class SeedReport
{
    public string Mode { get; set; } = "missing-only";

    public bool Executed { get; set; } = true;

    public string? SkippedReason { get; set; }

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset CompletedAt { get; set; }

    public long DurationMs { get; set; }

    public List<SeedCategoryResult> Categories { get; set; } = [];

    public int Inserted => this.Categories.Sum(item => item.Inserted);

    public int Updated => this.Categories.Sum(item => item.Updated);

    public int Skipped => this.Categories.Sum(item => item.Skipped);

    public int Deleted => this.Categories.Sum(item => item.Deleted);

    public int MarkedSystem => this.Categories.Sum(item => item.MarkedSystem);

    public SeedCategoryResult Category(string name)
    {
        SeedCategoryResult? existing = this.Categories.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var created = new SeedCategoryResult { Name = name };
        this.Categories.Add(created);
        return created;
    }
}
