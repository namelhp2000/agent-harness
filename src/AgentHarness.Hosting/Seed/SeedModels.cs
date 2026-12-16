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

    /// <summary>所属层：core / platform / content / demo / code。</summary>
    public string Layer { get; set; } = "core";

    /// <summary>来源：json 或 code:完整类名。</summary>
    public string Source { get; set; } = "json";

    public int Inserted { get; set; }

    public int Updated { get; set; }

    public int Skipped { get; set; }

    public int Deleted { get; set; }

    public int MarkedSystem { get; set; }

    public List<string> Messages { get; set; } = [];
}

/// <summary>按层聚合的种子结果；统计由该层各分类汇总。</summary>
public sealed class SeedLayerResult
{
    public required string Name { get; init; }

    public List<SeedCategoryResult> Categories { get; set; } = [];

    public int Inserted => this.Categories.Sum(item => item.Inserted);

    public int Updated => this.Categories.Sum(item => item.Updated);

    public int Skipped => this.Categories.Sum(item => item.Skipped);

    public int Deleted => this.Categories.Sum(item => item.Deleted);

    public int MarkedSystem => this.Categories.Sum(item => item.MarkedSystem);
}

/// <summary>一次种子执行的完整结果，可持久化到 ah_meta(seed.lastReport) 供查询。</summary>
public sealed class SeedReport
{
    public string Mode { get; set; } = "missing-only";

    /// <summary>本次加载的种子 profile：minimal / standard / demo。</summary>
    public string Profile { get; set; } = SeedProfiles.Standard;

    public bool Executed { get; set; } = true;

    public string? SkippedReason { get; set; }

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset CompletedAt { get; set; }

    public long DurationMs { get; set; }

    public List<SeedCategoryResult> Categories { get; set; } = [];

    /// <summary>按层聚合的统计（与 Categories 同源，便于前端/日志直接展示）。</summary>
    public List<SeedLayerResult> Layers { get; set; } = [];

    public int Inserted => this.Categories.Sum(item => item.Inserted);

    public int Updated => this.Categories.Sum(item => item.Updated);

    public int Skipped => this.Categories.Sum(item => item.Skipped);

    public int Deleted => this.Categories.Sum(item => item.Deleted);

    public int MarkedSystem => this.Categories.Sum(item => item.MarkedSystem);

    public SeedCategoryResult Category(string name, string layer = "core", string source = "json")
    {
        SeedCategoryResult? existing = this.Categories.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.Source, source, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var created = new SeedCategoryResult { Name = name, Layer = layer, Source = source };
        this.Categories.Add(created);
        SeedLayerResult? layerResult = this.Layers.FirstOrDefault(item =>
            string.Equals(item.Name, layer, StringComparison.OrdinalIgnoreCase));
        if (layerResult is null)
        {
            layerResult = new SeedLayerResult { Name = layer };
            this.Layers.Add(layerResult);
        }

        layerResult.Categories.Add(created);
        return created;
    }
}
