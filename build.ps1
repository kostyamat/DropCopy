# Builds DropCopy and its installer.
#   .\build.ps1            build, test, installer
#   .\build.ps1 -NoTests   skip the engine tests
# Output: dist\DropCopy-<version>-setup.exe
param([switch]$NoTests)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
. "$root\tools\env.ps1"

function Step($text) { Write-Host ""; Write-Host "==> $text" -ForegroundColor Cyan }

# ---- 1. FFmpeg, carried inside the installer --------------------------------------------
Step "FFmpeg"
$deps = Join-Path $root '.deps'
$ffDir = Join-Path $deps 'ffmpeg'
New-Item -ItemType Directory $deps -Force | Out-Null
$zip = Get-ChildItem $deps -Filter 'ffmpeg*essentials*.zip' | Sort-Object LastWriteTime | Select-Object -Last 1
if (-not $zip) {
    $url = 'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip'
    $out = Join-Path $deps 'ffmpeg-release-essentials.zip'
    Write-Host "downloading $url"
    $req = [Net.HttpWebRequest]::Create($url); $resp = $req.GetResponse(); $total = $resp.ContentLength
    $in = $resp.GetResponseStream(); $fs = [IO.File]::Create($out); $buf = New-Object byte[] 1MB; $done = 0; $last = [DateTime]::Now
    while (($n = $in.Read($buf, 0, $buf.Length)) -gt 0) {
        $fs.Write($buf, 0, $n); $done += $n
        if (([DateTime]::Now - $last).TotalSeconds -ge 2) { Write-Host ("  {0:N1} / {1:N1} MB" -f ($done / 1MB), ($total / 1MB)); $last = [DateTime]::Now }
    }
    $fs.Close(); $in.Close()
    $expected = ((Invoke-WebRequest "$url.sha256" -UseBasicParsing).Content | ForEach-Object { if ($_ -is [byte[]]) { [Text.Encoding]::ASCII.GetString($_) } else { $_ } }).Trim().Split(' ')[0]
    if ((Get-FileHash $out -Algorithm SHA256).Hash -ne $expected) { throw "FFmpeg checksum mismatch" }
    $zip = Get-Item $out
}
if (-not (Test-Path "$ffDir\ffmpeg.exe") -or (Get-Item "$ffDir\ffmpeg.exe").LastWriteTime -lt $zip.LastWriteTime) {
    Write-Host "extracting ffmpeg.exe from $($zip.Name)"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    New-Item -ItemType Directory $ffDir -Force | Out-Null
    $a = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
    try {
        $a.Entries | Where-Object { $_.FullName -like '*/bin/ffmpeg.exe' } | ForEach-Object { [IO.Compression.ZipFileExtensions]::ExtractToFile($_, "$ffDir\ffmpeg.exe", $true) }
        $a.Entries | Where-Object { $_.Name -eq 'LICENSE' } | Select-Object -First 1 | ForEach-Object { [IO.Compression.ZipFileExtensions]::ExtractToFile($_, "$ffDir\LICENSE.txt", $true) }
        $a.Entries | Where-Object { $_.Name -eq 'README.txt' } | Select-Object -First 1 | ForEach-Object { [IO.Compression.ZipFileExtensions]::ExtractToFile($_, "$ffDir\README.txt", $true) }
    } finally { $a.Dispose() }
}
$ffVersion = (((& "$ffDir\ffmpeg.exe" -hide_banner -version | Select-Object -First 1) -split ' ')[2] -split '-')[0]
Write-Host "ffmpeg $ffVersion"

# ---- 2. the program --------------------------------------------------------------------
Step "Languages"
& "$root\tools\check-lang.ps1"

Step "Build"
dotnet build "$root\src\DropCopy\DropCopy.csproj" -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed" }
$bin = "$root\src\DropCopy\bin\Release\net48"
$version = (Get-Item "$bin\DropCopy.exe").VersionInfo.ProductVersion -replace '\+.*$', ''
Write-Host ("DropCopy {0}: {1:N0} KB" -f $version, ((Get-Item "$bin\DropCopy.exe").Length / 1KB))

# ---- 3. engine tests against real robocopy, in %TEMP% ----------------------------------------
if (-not $NoTests) {
    Step "Tests"
    dotnet build "$root\tests\DropCopy.Tests\DropCopy.Tests.csproj" -c Release -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "test build failed" }
    $tbin = "$root\tests\DropCopy.Tests\bin\Release\net48"
    New-Item -ItemType Directory "$tbin\ffmpeg" -Force | Out-Null
    Copy-Item "$ffDir\ffmpeg.exe" "$tbin\ffmpeg\ffmpeg.exe" -Force
    $scratch = Join-Path $env:TEMP 'DropCopy-tests'
    New-Item -ItemType Directory $scratch -Force | Out-Null
    & "$tbin\DropCopy.Tests.exe" $scratch
    if ($LASTEXITCODE -ne 0) { throw "tests failed" }
}

# ---- 4. installer --------------------------------------------------------------------------
Step "Installer"
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 not found: winget install JRSoftware.InnoSetup" }
New-Item -ItemType Directory "$root\dist" -Force | Out-Null
& $iscc /Q "/DAppVersion=$version" "/DFfmpegVersion=$ffVersion" "/DBinDir=$bin" "/DFfmpegDir=$ffDir" "/O$root\dist" "$root\installer\DropCopy.iss"
if ($LASTEXITCODE -ne 0) { throw "installer build failed" }
$setup = Get-Item "$root\dist\DropCopy-$version-setup.exe"
Write-Host ""
Write-Host ("DONE: {0}  ({1:N1} MB)" -f $setup.FullName, ($setup.Length / 1MB)) -ForegroundColor Green
