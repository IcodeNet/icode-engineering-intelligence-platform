# Export 10 closed PRs from a GitHub repo into the Golden test set.
# Uses closed PRs (with existing review comments) as a testing ground for EIP.
# Usage: .\export-10-closed-prs.ps1 [-Repo owner/repo] [-CasesDir path]
# Requires: gh CLI. Uses export-pr-to-golden.ps1 for each PR.

param(
    [string] $Repo = "",
    [string] $CasesDir = ""
)

$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exportScript = Join-Path $scriptDir "export-pr-to-golden.ps1"
if (-not (Test-Path $exportScript)) { Write-Error "Missing: $exportScript" }

$ghArgs = @()
if ($Repo) { $ghArgs = @("-R", $Repo) }

Write-Host "Listing 10 closed PRs..."
$prList = gh pr list --state closed --limit 10 --json number @ghArgs 2>&1
if ($LASTEXITCODE -ne 0) { Write-Error "Failed to list PRs (gh pr list). Check repo and gh auth." }
$prs = $prList | ConvertFrom-Json
if ($prs.Count -eq 0) {
    Write-Host "No closed PRs found."
    exit 0
}

Write-Host "Found $($prs.Count) closed PR(s). Exporting..."
$exported = 0
foreach ($p in $prs) {
    $n = $p.number
    try {
        & $exportScript -PrNumber $n -Repo $Repo -CasesDir $CasesDir
        $exported++
    } catch {
        Write-Host "  (Skipped PR #$n)"
    }
}

Write-Host ""
Write-Host "Exported $exported case(s)."
Write-Host "Next: bootstrap expected findings from current EIP output, then run GoldenSetTests:"
Write-Host "  cd review-host && dotnet run --project tools/BootstrapGolden -- --cases src/ReviewHost.Tests/Golden/Cases"
Write-Host "  dotnet test src/ReviewHost.Tests/ReviewHost.Tests.csproj --filter GoldenSetTests"
