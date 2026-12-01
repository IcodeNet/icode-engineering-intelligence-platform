namespace ReviewHost.Tests.Skills;

/// <summary>A temporary repository checkout and, beside it and outside it, an ingest directory.</summary>
internal sealed class IngestWorkspace : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "eip-ingest-" + Guid.NewGuid().ToString("N"));
    public string Repo => Path.Combine(Root, "repo");
    public string Ingest => Path.Combine(Root, "ingest");

    public IngestWorkspace()
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Ingest);
    }

    public string WritePolicy(string yaml)
    {
        var path = Path.Combine(Root, "policy-" + Guid.NewGuid().ToString("N") + ".yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    /// <summary>Writes a file under the ingest directory.</summary>
    public string WriteIngest(string relativePath, string content)
    {
        var path = Path.Combine(Ingest, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Writes a file under the repository checkout.</summary>
    public void WriteRepo(string relativePath, string content)
    {
        var path = Path.Combine(Repo, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Copies a fixture from <c>Fixtures/Sarif</c> into the ingest directory.</summary>
    public void CopyFixture(string name) =>
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Sarif", name), Path.Combine(Ingest, name), true);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort clean-up of the temporary workspace.
        }
    }
}
