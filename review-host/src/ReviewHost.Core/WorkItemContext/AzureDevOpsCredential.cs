// Opaque credential for Azure DevOps API. Never log or serialize; use only to set Authorization header.

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;

namespace ReviewHost.Core;

/// <summary>Azure DevOps credential (PAT for Basic auth, or OAuth from az CLI for Bearer). Never log or write to artifacts.</summary>
public sealed class AzureDevOpsCredential
{
    internal bool UseBearer { get; }
    internal string Token { get; }

    internal AzureDevOpsCredential(bool useBearer, string token)
    {
        UseBearer = useBearer;
        Token = token;
    }

    /// <summary>A fixed text, so a credential that reaches a log line or an exception message by string interpolation shows no token.</summary>
    public override string ToString() => "AzureDevOpsCredential(redacted)";

    internal void ApplyTo(HttpRequestMessage request)
    {
        if (UseBearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        else
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + Token)));
    }
}

/// <summary>Resolves Azure DevOps credential from env (PAT) or az CLI (Bearer). Secrets only from env; never from policy.</summary>
public static class AzureDevOpsCredentialResolver
{
    private const string AzureDevOpsResourceId = "499b84ac-1321-427f-aa17-267ca6975798";

    /// <summary>Gets credential from EIP_AZURE_DEVOPS_PAT / AZURE_DEVOPS_PAT (PAT), or from az account get-access-token when PAT not set. Returns null if no credential available. Never log the return value.</summary>
    public static AzureDevOpsCredential? GetCredential()
    {
        var pat = Environment.GetEnvironmentVariable("EIP_AZURE_DEVOPS_PAT") ?? Environment.GetEnvironmentVariable("AZURE_DEVOPS_PAT");
        if (!string.IsNullOrWhiteSpace(pat))
            return new AzureDevOpsCredential(useBearer: false, pat.Trim());

        try
        {
            var psi = new ProcessStartInfo("az")
            {
                ArgumentList = { "account", "get-access-token", "--resource", AzureDevOpsResourceId, "--query", "accessToken", "-o", "tsv" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return null;
            var token = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(TimeSpan.FromSeconds(10));
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(token)) return null;
            return new AzureDevOpsCredential(useBearer: true, token);
        }
        catch
        {
            return null;
        }
    }
}
