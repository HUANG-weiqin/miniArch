param(
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$solution = Join-Path $repoRoot "miniArch.sln"

# miniArch.sln is the single list of projects that must compile: every tracked
# csproj (tools, soak harnesses and samples included) has to be in it.
$inSolution = & dotnet sln $solution list | Where-Object { $_ -like "*.csproj" } | ForEach-Object { $_.Trim().Replace("/", "\") }
$missing = & git -C $repoRoot ls-files "*.csproj" | ForEach-Object { $_.Replace("/", "\") } | Where-Object { $inSolution -notcontains $_ }
if ($missing) {
    Write-Error "Tracked projects missing from miniArch.sln: $($missing -join ', ')"
    exit 1
}

& dotnet build $solution -c $Configuration -v minimal
