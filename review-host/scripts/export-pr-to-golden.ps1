# Export a GitHub PR to the Golden test set format using gh CLI.
# Usage: .\export-pr-to-golden.ps1 -PrNumber <PR_NUMBER> [-Repo owner/repo] [-CasesDir path]
#   PrNumber  - Pull request number (e.g. 42)
#   Repo      - Optional: owner/repo (e.g. acme-co/acme-orders-web). Default: current repo from gh.
#   CasesDir  - Optional: path to Golden/Cases. Default: ..\src\ReviewHost.Tests\Golden\Cases
#
# Requires: gh (GitHub CLI). Run from review-host/scripts or review-host.
# After export: run EIP against the PR, then manually curate expected_findings.json.

param(
    [Parameter(Mandatory = $true)]
    [int] $PrNumber,
    [string] $Repo = "",
    [string] $CasesDir = ""
)

$ErrorActionPreference = "Stop"

$ghArgs = @()
if ($Repo) { $ghArgs += "-R", $Repo }

# Resolve cases dir
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$defaultCases = Join-Path $scriptDir "..\src\ReviewHost.Tests\Golden\Cases"
if (-not (Test-Path $defaultCases)) { $defaultCases = (Resolve-Path (Join-Path $scriptDir "..")).Path + "\src\ReviewHost.Tests\Golden\Cases" }
$casesDir = if ($CasesDir) { $CasesDir } else { $defaultCases }
if (-not (Test-Path $casesDir)) {
    Write-Error "Cases directory not found: $casesDir"
}

Write-Host "Fetching PR #$PrNumber..."
$diffOutput = gh pr diff $PrNumber @ghArgs 2>&1
if ($LASTEXITCODE -ne 0) { Write-Error "Failed to get diff (gh pr diff $PrNumber). Check PR number and repo." }
# Ensure single string (PowerShell captures multi-line as array)
$diff = if ($diffOutput -is [string]) { $diffOutput } else { $diffOutput -join "`n" }

$filesJson = gh pr view $PrNumber @ghArgs --json files 2>&1
if ($LASTEXITCODE -ne 0) { Write-Error "Failed to get files (gh pr view $PrNumber --json files)." }

$files = ($filesJson | ConvertFrom-Json).files
$changedFiles = @($files | ForEach-Object { $_.path })
if ($changedFiles.Count -eq 0) {
    Write-Error "No changed files returned for PR #$PrNumber"
}

$policyYaml = @"
prRisk:
  enabled: true
  warnIfChangedFilesOver: 100
  warnIfDiffLinesOver: 5000
  warnIfDeletesUnderPaths: []
  warnIfComponentComplexityOver: 5
  warnIfConditionalLogicOver: 5
  warnIfBranchingLogicOver: 5
  warnIfCyclomaticComplexityOver: 10
  warnIfDataApiDependencyFilesOver: 2
  warnIfRiskScoreOver: 50
"@

$repoSlug = if ($Repo) { $Repo.Replace("/", "-") } else { "local" }
$caseName = "pr-$PrNumber-$repoSlug"
$caseDir = Join-Path $casesDir $caseName
New-Item -ItemType Directory -Force -Path $caseDir | Out-Null

$caseObj = @{
    repoRoot     = "."
    changedFiles = $changedFiles
    unifiedDiff  = $diff
    policyYaml   = $policyYaml
}
$caseJson = $caseObj | ConvertTo-Json -Depth 10 -Compress
Set-Content -Path (Join-Path $caseDir "case.json") -Value $caseJson -Encoding UTF8 -NoNewline
Set-Content -Path (Join-Path $caseDir "expected_findings.json") -Value "[]" -Encoding UTF8

Write-Host "Exported to $caseDir"
Write-Host "  - case.json (diff + changed files + policy)"
Write-Host "  - expected_findings.json (empty; add expected finding IDs after manual review)"
Write-Host ""
Write-Host "Next steps:"
Write-Host "  1. Run EIP on this PR (or use the exported diff) and note which findings are true positives."
Write-Host "  2. Edit expected_findings.json and add entries like: {\"id\": \"PrRisk-CyclomaticComplexity\"} for each verified finding."
Write-Host "  3. Run tests: dotnet test --filter GoldenSetTests"
