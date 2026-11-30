# Lists dead-code candidates among the types and methods declared under src/.
#
# Unused private members are already a build error (Directory.Build.props sets
# EnforceCodeStyleInBuild and WarningsAsErrors IDE0051;IDE0052), so this scan
# targets what the compiler cannot see: internal and public members, plus
# private members the analyzer skips. It is name-based: every tracked *.cs file
# is read once, comments and plain "..." literals are stripped per line, and a
# candidate counts as referenced when its name appears as a whole word on any
# other line. Same-named members in different types are not told apart, so a
# clean result is not proof; the compiler build after a deletion is.
#
# Categories:
#   UNUSED            private/internal member or type with no reference (exit code 1)
#   TEST-ONLY         internal member referenced only outside src/ (tests, tools, samples)
#   NO IN-REPO CALLER public member with no reference anywhere in the repo (API, informational)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$files = & git -C $repoRoot ls-files -- "*.cs"

# Plain literals only: interpolated $"..." strings keep their {expressions}.
$stringLiteral = [regex]'(?<![$@])"(?:[^"\\]|\\.)*"'
$lineComment = [regex]'//.*$'
$word = [regex]'\b[A-Za-z_]\w*\b'
$typeDef = [regex]'^\s*(public|internal|private)\s+(?:(?:static|sealed|abstract|readonly|unsafe|partial|ref|new)\s+)*(?:class|struct|interface|enum|record(?:\s+struct|\s+class)?)\s+(\w+)'
$methodDef = [regex]'^\s*(public|internal|private)\s+(?:(?:static|virtual|abstract|sealed|readonly|unsafe|partial|async|extern|new|ref)\s+)*[\w.]+(?:<.*?>)?(?:\[\])*\??\s+(\w+)\s*(?:<[^()]*>)?\s*\('
$skipNames = [regex]'^(Equals|GetHashCode|ToString|GetEnumerator|Dispose|Deconstruct|Main)$|ForTesting$'

# word -> list of "file:line" occurrences (one entry per line)
$occurrences = @{}
$candidates = [System.Collections.Generic.List[object]]::new()

foreach ($file in $files) {
    $lines = [System.IO.File]::ReadAllLines((Join-Path $repoRoot $file))
    $isSrc = $file.StartsWith("src/")
    for ($i = 0; $i -lt $lines.Length; $i++) {
        $code = $lineComment.Replace($stringLiteral.Replace($lines[$i], '""'), '')
        $site = "${file}:$($i + 1)"

        $seen = @{}
        foreach ($m in $word.Matches($code)) {
            if ($seen.ContainsKey($m.Value)) { continue }
            $seen[$m.Value] = $true
            if (-not $occurrences.ContainsKey($m.Value)) {
                $occurrences[$m.Value] = [System.Collections.Generic.List[string]]::new()
            }
            $occurrences[$m.Value].Add($site)
        }

        if (-not $isSrc) { continue }
        foreach ($def in @($typeDef, $methodDef)) {
            $m = $def.Match($code)
            if ($m.Success -and -not $skipNames.IsMatch($m.Groups[2].Value)) {
                $candidates.Add([pscustomobject]@{
                    Access = $m.Groups[1].Value
                    Kind   = if ($def -eq $typeDef) { "type" } else { "method" }
                    Name   = $m.Groups[2].Value
                    File   = $file
                    Site   = $site
                })
                break
            }
        }
    }
}

$unused = 0
foreach ($c in $candidates | Sort-Object Access, File, Name) {
    $refs = @($occurrences[$c.Name] | Where-Object { $_ -ne $c.Site })
    $srcRefs = @($refs | Where-Object { $_.StartsWith("src/") })
    $label = $null
    switch ($c.Access) {
        "private" {
            # partial classes span files, so any src/ reference counts
            if ($srcRefs.Count -eq 0) { $label = "UNUSED" }
        }
        "internal" {
            if ($refs.Count -eq 0) { $label = "UNUSED" }
            elseif ($srcRefs.Count -eq 0) { $label = "TEST-ONLY" }
        }
        "public" {
            if ($refs.Count -eq 0) { $label = "NO IN-REPO CALLER" }
        }
    }
    if (-not $label) { continue }
    if ($label -eq "UNUSED") { $unused++ }
    $color = if ($label -eq "UNUSED") { "Red" } else { "Yellow" }
    Write-Host ("  {0,-17} {1} {2} {3}  ({4})" -f $label, $c.Access, $c.Kind, $c.Name, $c.Site) -ForegroundColor $color
}

Write-Host ""
Write-Host "Scanned $($candidates.Count) types/methods under src/ against $($files.Count) tracked .cs files."
if ($unused -gt 0) {
    Write-Host "$unused UNUSED candidate(s). Confirm with a caller search, delete, and rebuild." -ForegroundColor Red
    exit 1
}
Write-Host "No UNUSED candidates." -ForegroundColor Green
exit 0
