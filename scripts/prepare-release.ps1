# Jot Windows 双形态发布打包与更新清单生成脚本 (Windows PowerShell 5.1)
param(
    [switch]$Prerelease,
    [switch]$SkipPublish,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
$CsprojPath = Join-Path $Root 'Journal.csproj'
$ReleaseDir = Join-Path $Root 'Release'
$InstallerDir = Join-Path $Root 'Installer'
$SetupCsproj = Join-Path $InstallerDir 'JotSetup\JotSetup.csproj'
$UninstallerPath = Join-Path $InstallerDir 'Uninstall.exe'

[xml]$csprojXml = Get-Content -LiteralPath $CsprojPath -Raw -Encoding UTF8
$Version = ($csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Journal.csproj 版本号无效：$Version"
}

$Tag = "v$Version"
$PublishDir = Join-Path $ReleaseDir "Publish-$Tag"
$PortableZip = Join-Path $ReleaseDir "Jot_Portable_$Tag.zip"
$PayloadZip = Join-Path $InstallerDir 'Jot_Payload.zip'
$SetupExe = Join-Path $ReleaseDir "Jot_Setup_$Tag.exe"
$SumsPath = Join-Path $ReleaseDir "Jot_${Tag}_SHA256SUMS.txt"
$ManifestPath = Join-Path $ReleaseDir 'Jot-updates.json'
$NotesPath = Join-Path $ReleaseDir "notes-$Tag.md"

New-Item -ItemType Directory -Force -Path $ReleaseDir | Out-Null

if (-not $SkipPublish) {
    Write-Host "[1/5] 发布自包含 WinUI 3 应用 ($Tag)..." -ForegroundColor Cyan
    if (Test-Path -LiteralPath $PublishDir) {
        Remove-Item -LiteralPath $PublishDir -Recurse -Force
    }
    $publishArgs = @('publish', $CsprojPath, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:WindowsAppSDKSelfContained=true', '-o', $PublishDir)
    if ($NoRestore) { $publishArgs += '--no-restore' }
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 ($LASTEXITCODE)" }
}

if (-not (Test-Path -LiteralPath (Join-Path $PublishDir 'Jot.exe'))) {
    throw "发布目录缺少 Jot.exe：$PublishDir"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

Write-Host "[2/5] 生成便携版压缩包 Jot_Portable_$Tag.zip..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $PortableZip) { Remove-Item -LiteralPath $PortableZip -Force }
[IO.Compression.ZipFile]::CreateFromDirectory($PublishDir, $PortableZip, [IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "[3/5] 生成安装载荷并编译安装器 Jot_Setup_$Tag.exe..." -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $SetupCsproj)) {
    throw "缺少安装器工程：$SetupCsproj"
}
if (Test-Path -LiteralPath $PayloadZip) { Remove-Item -LiteralPath $PayloadZip -Force }
$StageDir = Join-Path $ReleaseDir ".payload-stage-$Tag"
if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force }
Copy-Item -LiteralPath $PublishDir -Destination $StageDir -Recurse -Force
if (Test-Path -LiteralPath $UninstallerPath) {
    Copy-Item -LiteralPath $UninstallerPath -Destination (Join-Path $StageDir 'Uninstall.exe') -Force
}
[IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $PayloadZip, [IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -LiteralPath $StageDir -Recurse -Force

$SetupOutDir = Join-Path $InstallerDir 'JotSetup\bin\Release\net48'
if (Test-Path -LiteralPath $SetupOutDir) { Remove-Item -LiteralPath $SetupOutDir -Recurse -Force }
$SetupArgs = @('build', $SetupCsproj, '-c', 'Release', "-p:Version=$Version", "-p:AssemblyName=Jot_Setup_$Tag")
if ($NoRestore) { $SetupArgs += '--no-restore' }
& dotnet @SetupArgs
if ($LASTEXITCODE -ne 0) { throw "安装器编译失败 ($LASTEXITCODE)" }
$BuiltSetupExe = Join-Path $SetupOutDir "Jot_Setup_$Tag.exe"
if (-not (Test-Path -LiteralPath $BuiltSetupExe)) {
    throw "未找到编译产物：$BuiltSetupExe"
}
Copy-Item -LiteralPath $BuiltSetupExe -Destination $SetupExe -Force

Write-Host "[4/5] 计算 SHA-256 与生成 Jot_${Tag}_SHA256SUMS.txt..." -ForegroundColor Cyan
$BaseDownload = "https://github.com/met-tk/Jot/releases/download/$Tag"
$AssetSpecs = @(
    @{ Name = "Jot_Setup_$Tag.exe"; Path = $SetupExe },
    @{ Name = "Jot_Portable_$Tag.zip"; Path = $PortableZip }
)

$Assets = @()
$SumLines = @()
foreach ($spec in $AssetSpecs) {
    $fi = Get-Item -LiteralPath $spec.Path
    $hash = (Get-FileHash -LiteralPath $spec.Path -Algorithm SHA256).Hash.ToLowerInvariant()
    $SumLines += "$hash  $($spec.Name)"
    $Assets += [ordered]@{
        name = $spec.Name
        size = [int64]$fi.Length
        state = 'uploaded'
        digest = "sha256:$hash"
        browser_download_url = "$BaseDownload/$($spec.Name)"
    }
}

$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText($SumsPath, ($SumLines -join "`n") + "`n", $Utf8NoBom)

$SumsInfo = Get-Item -LiteralPath $SumsPath
$SumsHash = (Get-FileHash -LiteralPath $SumsPath -Algorithm SHA256).Hash.ToLowerInvariant()
$Assets += [ordered]@{
    name = "Jot_${Tag}_SHA256SUMS.txt"
    size = [int64]$SumsInfo.Length
    state = 'uploaded'
    digest = "sha256:$SumsHash"
    browser_download_url = "$BaseDownload/Jot_${Tag}_SHA256SUMS.txt"
}

Write-Host "[5/5] 生成 Jot-updates.json 更新清单..." -ForegroundColor Cyan
$Body = if (Test-Path -LiteralPath $NotesPath) {
    (Get-Content -LiteralPath $NotesPath -Raw -Encoding UTF8).Trim()
} else {
    "## Jot $Tag`n- 发布 Jot $Tag 更新"
}

$Manifest = @(
    [ordered]@{
        tag_name = $Tag
        html_url = "https://github.com/met-tk/Jot/releases/tag/$Tag"
        draft = $false
        prerelease = [bool]$Prerelease
        published_at = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        body = $Body
        assets = $Assets
    }
)
$ManifestJson = ConvertTo-Json -InputObject @($Manifest) -Depth 6
[IO.File]::WriteAllText($ManifestPath, $ManifestJson + "`n", $Utf8NoBom)

Write-Host ""
Write-Host "发布产物已就绪：" -ForegroundColor Green
foreach ($a in $Assets) {
    Write-Host "  $($a.name) ($($a.size) bytes)  $($a.digest)"
}
Write-Host "  Jot-updates.json"
