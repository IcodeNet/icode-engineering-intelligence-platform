using System.Security.Cryptography;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class RunStampTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-stamp-{Guid.NewGuid():N}");

    public RunStampTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string WritePolicy(string text)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Build_HashesTheEffectivePolicyBytes()
    {
        var path = WritePolicy("gate:\n  advisoryOnly: true\n");
        var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        var stamp = RunStampBuilder.Build(path, "base", "abc123", null);
        Assert.Equal(expected, stamp.Policy.Sha256);
        Assert.Equal(64, stamp.Policy.Sha256!.Length);
        Assert.Equal("base", stamp.Policy.Source);
    }

    [Fact]
    public void Build_SameBytesGiveTheSameHash_AndAnEditChangesIt()
    {
        var a = WritePolicy("gate:\n  advisoryOnly: true\n");
        var b = WritePolicy("gate:\n  advisoryOnly: true\n");
        var c = WritePolicy("gate:\n  advisoryOnly: false\n");
        Assert.Equal(RunStampBuilder.Build(a, null, null, null).Policy.Sha256, RunStampBuilder.Build(b, null, null, null).Policy.Sha256);
        Assert.NotEqual(RunStampBuilder.Build(a, null, null, null).Policy.Sha256, RunStampBuilder.Build(c, null, null, null).Policy.Sha256);
    }

    [Fact]
    public void Build_RepoSha256_IsTheHashOfTheRepositoryPolicyFile_NotTheMergedOne()
    {
        var merged = WritePolicy("gate:\n  advisoryOnly: true\nsecretScan:\n  enabled: true\n");
        var repo = WritePolicy("secretScan:\n  enabled: true\n");
        var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(repo))).ToLowerInvariant();
        var stamp = RunStampBuilder.Build(merged, "head", null, null, null, repo);
        Assert.Equal(expected, stamp.Policy.RepoSha256);
        Assert.NotEqual(stamp.Policy.Sha256, stamp.Policy.RepoSha256);
    }

    [Fact]
    public void Build_RepoSha256_IsNullWhenTheRepositoryPolicyIsMissingOrNotGiven()
    {
        var merged = WritePolicy("gate:\n  advisoryOnly: true\n");
        Assert.Null(RunStampBuilder.Build(merged, null, null, null).Policy.RepoSha256);
        Assert.Null(RunStampBuilder.Build(merged, null, null, null, null, Path.Combine(_dir, "missing.yml")).Policy.RepoSha256);
    }

    [Fact]
    public void Build_MissingPolicy_HasNoHash()
    {
        Assert.Null(RunStampBuilder.Build(Path.Combine(_dir, "missing.yml"), null, null, null).Policy.Sha256);
        Assert.Null(RunStampBuilder.Build(null, null, null, null).Policy.Sha256);
        Assert.Null(RunStampBuilder.Build("", null, null, null).Policy.Sha256);
    }

    [Fact]
    public void Build_CommitPrefersEipCommitThenEipRef()
    {
        Assert.Equal("abc123", RunStampBuilder.Build(null, null, " abc123 ", "v1.2.3").Eip.Commit);
        Assert.Equal("v1.2.3", RunStampBuilder.Build(null, null, null, "v1.2.3").Eip.Commit);
        Assert.Equal("v1.2.3", RunStampBuilder.Build(null, null, "  ", "v1.2.3").Eip.Commit);
        Assert.Null(RunStampBuilder.Build(null, null, null, null).Eip.Commit);
    }

    [Fact]
    public void Build_BlankSourceIsNull_AndVersionIsNeverEmpty()
    {
        var stamp = RunStampBuilder.Build(null, "  ", null, null);
        Assert.Null(stamp.Policy.Source);
        Assert.False(string.IsNullOrWhiteSpace(stamp.Eip.Version));
        Assert.Equal("head-fallback", RunStampBuilder.Build(null, "head-fallback", null, null).Policy.Source);
    }

    [Fact]
    public void FindingsJson_CarriesThePolicyAndEipStamp()
    {
        var stamp = new RunStamp(new PolicyStamp(new string('a', 64), "base", new string('c', 64)), new EipStamp("1.0.0+abc", "abc123"));
        ArtifactWriter.Write(_dir, Array.Empty<Finding>(), new ArtifactMetadata { Stamp = stamp });
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "findings.json")));
        Assert.Equal("1.7", doc.RootElement.GetProperty("schemaVersion").GetString());
        var policy = doc.RootElement.GetProperty("policy");
        Assert.Equal(new string('a', 64), policy.GetProperty("sha256").GetString());
        Assert.Equal(new string('c', 64), policy.GetProperty("repoSha256").GetString());
        Assert.Equal("base", policy.GetProperty("source").GetString());
        var eip = doc.RootElement.GetProperty("eip");
        Assert.Equal("1.0.0+abc", eip.GetProperty("version").GetString());
        Assert.Equal("abc123", eip.GetProperty("commit").GetString());
    }

    [Fact]
    public void FindingsJson_WithoutAStamp_HasNullPolicyAndEip()
    {
        ArtifactWriter.Write(_dir, Array.Empty<Finding>());
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "findings.json")));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("policy").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("eip").ValueKind);
    }

    [Fact]
    public void RunSummary_CarriesThePolicyAndEipStamp()
    {
        var stamp = new RunStamp(new PolicyStamp(new string('b', 64), "head-fallback", new string('d', 64)), new EipStamp("1.0.0", "def456"));
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), new ArtifactMetadata { Stamp = stamp }, gatePassed: true);
        Assert.Equal("1.13", summary.SchemaVersion);
        RunSummaryWriter.Write(_dir, summary);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "run-summary.json")));
        Assert.Equal(new string('b', 64), doc.RootElement.GetProperty("Policy").GetProperty("Sha256").GetString());
        Assert.Equal(new string('d', 64), doc.RootElement.GetProperty("Policy").GetProperty("RepoSha256").GetString());
        Assert.Equal("head-fallback", doc.RootElement.GetProperty("Policy").GetProperty("Source").GetString());
        Assert.Equal("1.0.0", doc.RootElement.GetProperty("Eip").GetProperty("Version").GetString());
        Assert.Equal("def456", doc.RootElement.GetProperty("Eip").GetProperty("Commit").GetString());
    }
}
