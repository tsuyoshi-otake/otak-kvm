# Fails when a NuGet package of any project in otak-kvm.sln, direct or
# transitive, has a known vulnerability. The advisories come from the
# package sources (`dotnet list package --vulnerable`), so a run checks
# today's advisories against the restored (locked) graph. It never restores
# by itself (`dotnet list package` would, and could move off the lock files):
# CI runs it right after the locked restore, and a project without an assets
# file fails the audit (#40).
#
#   pwsh -NoProfile -File build/audit-packages.ps1
#   pwsh -NoProfile -File build/audit-packages.ps1 -Report saved.json
#
# -Report reads a saved `--format json` report instead of running dotnet,
# to check the script itself.

param(
    [string]$Report
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if ($Report) {
    $json = Get-Content -Raw -LiteralPath $Report
} else {
    $json = (& dotnet list (Join-Path $root 'otak-kvm.sln') package `
        --vulnerable --include-transitive --no-restore --format json --output-version 1) -join "`n"
    if ($LASTEXITCODE -ne 0) {
        Write-Output $json
        throw "dotnet list package failed (exit $LASTEXITCODE)"
    }
}

$result = $json | ConvertFrom-Json

# An unreachable source or a project without an assets file shows up as a
# problem, not as a finding: never read that as "nothing vulnerable".
$errors = @($result.problems | Where-Object { $_.level -eq 'error' })
# Through the pipeline: @($null) of a missing key would count as one entry.
$sources = @($result.sources | Where-Object { $_ })
$projects = @($result.projects | Where-Object { $_ })

$findings = @(foreach ($project in $projects) {
    foreach ($framework in $project.frameworks) {
        foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
            foreach ($advisory in $package.vulnerabilities) {
                '{0} [{1}] {2} {3}: {4} {5}' -f (Split-Path -Leaf $project.path),
                    $framework.framework, $package.id, $package.resolvedVersion,
                    $advisory.severity, $advisory.advisoryurl
            }
        }
    }
})

foreach ($problem in $errors) { Write-Output "error: $($problem.project): $($problem.text)" }
foreach ($finding in $findings) { Write-Output "vulnerable: $finding" }
Write-Output ("{0} projects, sources: {1}; {2} vulnerable package(s), {3} error(s)" -f `
    $projects.Count, ($sources -join ', '), $findings.Count, $errors.Count)

if ($errors.Count -gt 0) { throw "package audit could not complete" }
if ($sources.Count -eq 0 -or $projects.Count -eq 0) { throw "package audit checked nothing" }
if ($findings.Count -gt 0) { throw "vulnerable packages found" }
