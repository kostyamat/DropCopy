# Checks the interface languages before a build:
#  * every key the code and XAML use exists in en.lang (the base);
#  * every language has every key of en.lang and no extra ones;
#  * a translation keeps the same {0} {1} placeholders as English.
# Plural keys (File.*, Source.*) are allowed different forms per language.
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot '..\src\DropCopy'
$langDir = Join-Path $src 'Lang'

function Read-Lang($path) {
    $d = [ordered]@{}
    foreach ($line in [IO.File]::ReadAllLines($path, [Text.Encoding]::UTF8)) {
        if ($line -match '^\s*#' -or $line -notmatch '=') { continue }
        $i = $line.IndexOf('='); $d[$line.Substring(0, $i).Trim()] = $line.Substring($i + 1).Trim()
    }
    return $d
}
function Holes($s) { ([regex]::Matches($s, '\{(\d+)(:[^}]*)?\}') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique) -join ',' }
$isPlural = { param($k) $k -match '^(File|Source)\.(one|few|many|other)$' }

$en = Read-Lang "$langDir\en.lang"
$problems = @()

# keys used by the code
$used = @{}
Get-ChildItem $src -Recurse -Include *.cs, *.xaml | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | ForEach-Object {
    $text = [IO.File]::ReadAllText($_.FullName)
    foreach ($m in [regex]::Matches($text, 'Loc\.(?:T|F|Has)\("([^"]+)"')) { $used[$m.Groups[1].Value] = $_.Name }
    foreach ($m in [regex]::Matches($text, 'Loc\.T\(\w+ \? "([^"]+)" : "([^"]+)"\)')) { $used[$m.Groups[1].Value] = $_.Name; $used[$m.Groups[2].Value] = $_.Name }
    foreach ($m in [regex]::Matches($text, 'Loc\.F\(\w+ \? "([^"]+)" : "([^"]+)"')) { $used[$m.Groups[1].Value] = $_.Name; $used[$m.Groups[2].Value] = $_.Name }
    foreach ($m in [regex]::Matches($text, 'DynamicResource L\.([\w.]+)\}')) { $used[$m.Groups[1].Value] = $_.Name }
    foreach ($m in [regex]::Matches($text, 'SetResourceReference\([^,]+, "L\.([\w.]+)"')) { $used[$m.Groups[1].Value] = $_.Name }
}
# keys built from names at run time
'Pending','Copied','AlreadyThere','Recovered','Rescued','Failed','VerifyFailed','Excluded' | ForEach-Object { $used["St.$_"] = 'FileStatus' }
'Idle','Scan','Copy','Rescue','Repair','Verify','DeleteSource','Done' | ForEach-Object { $used["Phase.$_"] = 'Phase' }
'B','KB','MB','GB','TB','PerSec' | ForEach-Object { $used["Unit.$_"] = 'Fmt' }
'LessSec','S','MS','HM','DH' | ForEach-Object { $used["Dur.$_"] = 'Fmt' }
foreach ($k in $used.Keys) { if ($k.EndsWith('.')) { continue }   # prefixes such as "Err." + code
    if (-not $en.Contains($k)) { $problems += "en.lang lacks '$k' (used in $($used[$k]))" } }

foreach ($file in Get-ChildItem $langDir -Filter *.lang) {
    if ($file.Name -eq 'en.lang') { continue }
    $l = Read-Lang $file.FullName
    foreach ($k in $en.Keys) {
        if (& $isPlural $k) { continue }
        if (-not $l.Contains($k)) { $problems += "$($file.Name) lacks '$k'"; continue }
        if ((Holes $en[$k]) -ne (Holes $l[$k])) { $problems += "$($file.Name) '$k': placeholders {$(Holes $l[$k])} instead of {$(Holes $en[$k])}" }
    }
    foreach ($k in $l.Keys) { if (-not $en.Contains($k) -and -not (& $isPlural $k)) { $problems += "$($file.Name) has unknown key '$k'" } }
    foreach ($base in 'File', 'Source') {
        if (-not ($l.Keys | Where-Object { $_ -like "$base.*" })) { $problems += "$($file.Name) lacks plural forms of $base" }
    }
}

if ($problems.Count) { $problems | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }; throw "language files: $($problems.Count) problem(s)" }
Write-Host ("languages OK: {0} keys used, {1} languages" -f $used.Count, (Get-ChildItem $langDir -Filter *.lang).Count)
