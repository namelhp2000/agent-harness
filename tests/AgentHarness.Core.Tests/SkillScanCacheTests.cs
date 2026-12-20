using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Skills;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 技能扫描缓存与性能计数器：验证“签名不变复用、内容变化失效”，
/// 以及计数器快照只做累加、可清零（基线/优化对比依赖这两个不变量）。
/// </summary>
public sealed class SkillScanCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ah-skill-cache-" + Guid.NewGuid().ToString("N"));

    public SkillScanCacheTests()
    {
        SkillScanCache.Clear();
        Directory.CreateDirectory(Path.Combine(this._root, "alpha"));
    }

    [Fact]
    public void Signature_Is_Stable_For_Unchanged_Directory()
    {
        WriteSkill("alpha", "Alpha 技能");

        string first = SkillScanCache.Signature(this._root);
        string second = SkillScanCache.Signature(this._root);

        Assert.NotEqual("missing", first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void Signature_Changes_When_Skill_Content_Changes()
    {
        WriteSkill("alpha", "Alpha 技能");
        string before = SkillScanCache.Signature(this._root);

        // 修改时间精度在不同文件系统上可能一致，显式推进时间保证签名可区分。
        File.SetLastWriteTimeUtc(
            Path.Combine(this._root, "alpha", "SKILL.md"), DateTime.UtcNow.AddSeconds(5));
        WriteSkill("alpha", "Alpha 技能（已更新）");

        Assert.NotEqual(before, SkillScanCache.Signature(this._root));
    }

    [Fact]
    public void Signature_Changes_When_Script_Added()
    {
        WriteSkill("alpha", "Alpha 技能");
        Directory.CreateDirectory(Path.Combine(this._root, "alpha", "scripts"));
        string before = SkillScanCache.Signature(this._root);

        string script = Path.Combine(this._root, "alpha", "scripts", "run.sh");
        File.WriteAllText(script, "echo hi");
        File.SetLastWriteTimeUtc(script, DateTime.UtcNow.AddSeconds(5));
        Directory.SetLastWriteTimeUtc(Path.Combine(this._root, "alpha", "scripts"), DateTime.UtcNow.AddSeconds(5));

        Assert.NotEqual(before, SkillScanCache.Signature(this._root));
    }

    [Fact]
    public void Cache_Reuses_Parsed_Skills_And_Invalidates_On_Change()
    {
        WriteSkill("alpha", "Alpha 技能");
        List<string> files = SkillScanCache.EnumerateSkillFiles(this._root);
        string signature = SkillScanCache.ComputeSignature(this._root, files);
        var parsed = new List<AgentSkill>
        {
            new()
            {
                Name = "alpha",
                Description = "Alpha 技能",
                Body = "body",
                DirectoryPath = Path.Combine(this._root, "alpha"),
                SkillFilePath = Path.Combine(this._root, "alpha", "SKILL.md"),
                Origin = "external",
            },
        };

        SkillScanCache.Store(this._root, "external", signature, parsed);
        Assert.True(SkillScanCache.TryGet(this._root, "external", signature, out IReadOnlyList<AgentSkill> hit));
        Assert.Same(parsed[0], hit[0]);

        File.SetLastWriteTimeUtc(
            Path.Combine(this._root, "alpha", "SKILL.md"), DateTime.UtcNow.AddSeconds(9));
        Assert.False(SkillScanCache.TryGet(this._root, "external", SkillScanCache.Signature(this._root), out _));
        Assert.True(SkillScanCache.Invalidations >= 1);
    }

    [Fact]
    public void Missing_Directory_Has_Missing_Signature()
    {
        Assert.Equal("missing", SkillScanCache.Signature(Path.Combine(this._root, "nope")));
        Assert.Empty(SkillScanCache.EnumerateSkillFiles(Path.Combine(this._root, "nope")));
    }

    [Fact]
    public void Metrics_Counters_Accumulate_And_Reset()
    {
        HarnessMetrics.Reset();
        HarnessMetrics.Count("unit.counter");
        HarnessMetrics.Count("unit.counter", 4);
        using (HarnessMetrics.Measure("unit.timer"))
        {
            Thread.SpinWait(1000);
        }

        Assert.Equal(5, HarnessMetrics.CounterSnapshot()["unit.counter"]);
        Assert.True(HarnessMetrics.TimerSnapshot()["unit.timer"] >= 0);

        HarnessMetrics.Reset();
        Assert.Empty(HarnessMetrics.CounterSnapshot());
    }

    private void WriteSkill(string directory, string description)
    {
        string folder = Path.Combine(this._root, directory);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {directory}\ndescription: {description}\n---\n\n正文");
    }

    public void Dispose()
    {
        SkillScanCache.Clear();
        try
        {
            Directory.Delete(this._root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
