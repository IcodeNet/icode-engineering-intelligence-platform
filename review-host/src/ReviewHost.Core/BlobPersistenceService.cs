using Azure.Storage.Blobs;

namespace ReviewHost.Core;

/// <summary>
/// Uploads EIP artifacts (findings.json, run-summary.json, results.sarif) to Azure Blob Storage.
/// Container path: {repo}/{year-month}/{run-id}/
/// Uploads only when the policy has persistence.enabled: true and a connection string is present;
/// otherwise persistence is skipped.
/// </summary>
public static class BlobPersistenceService
{
    /// <summary>
    /// Upload happens only when the effective policy enables persistence and a connection string is present.
    /// </summary>
    public static bool ShouldPersist(PersistenceConfig config, bool connectionStringPresent)
        => config.Enabled && connectionStringPresent;

    public static async Task UploadAsync(
        string connectionString,
        string containerName,
        string outputDir,
        string? repository,
        string? runId)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Console.WriteLine("Blob persistence: skipped (no AZURE_STORAGE_CONNECTION_STRING).");
            return;
        }

        try
        {
            var client = new BlobServiceClient(connectionString);
            var container = client.GetBlobContainerClient(containerName);
            await container.CreateIfNotExistsAsync().ConfigureAwait(false);

            var repoSegment = SanitizePath(repository ?? "unknown");
            var dateSegment = DateTime.UtcNow.ToString("yyyy-MM");
            var runSegment = runId ?? Guid.NewGuid().ToString("N");
            var prefix = $"{repoSegment}/{dateSegment}/{runSegment}";

            var filesToUpload = new[] { "findings.json", "run-summary.json", "results.sarif", "report.md" };
            var uploaded = 0;

            foreach (var fileName in filesToUpload)
            {
                var localPath = Path.Combine(outputDir, fileName);
                if (!File.Exists(localPath))
                    continue;

                var blobName = $"{prefix}/{fileName}";
                var blobClient = container.GetBlobClient(blobName);

                await using var stream = File.OpenRead(localPath);
                await blobClient.UploadAsync(stream, overwrite: true).ConfigureAwait(false);
                uploaded++;
            }

            Console.WriteLine($"Blob persistence: uploaded {uploaded} artifact(s) to {containerName}/{prefix}/");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Blob persistence: failed ({ex.Message}). Continuing without persistence.");
        }
    }

    private static string SanitizePath(string input)
    {
        return input
            .Replace('\\', '/')
            .Replace(' ', '-')
            .ToLowerInvariant()
            .Trim('/');
    }
}
