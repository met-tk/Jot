# Windows PowerShell 5.1. Copied by Jot with a UTF-8 BOM before execution.
$ErrorActionPreference = 'Stop'
$updatesDir = $PSScriptRoot
$targetExe = $env:JOT_UPDATER_TARGET_EXE
$appDir = if ($env:JOT_UPDATER_APP_DIR) { $env:JOT_UPDATER_APP_DIR } else { Split-Path -Parent $targetExe }
$installer = $env:JOT_UPDATER_INSTALLER
$newDir = $env:JOT_UPDATER_NEW_DIR
$ready = $env:JOT_UPDATER_READY
$dataDir = if ($env:JOT_UPDATER_DATA_DIR) { $env:JOT_UPDATER_DATA_DIR } else { Split-Path -Parent $updatesDir }
$running = Join-Path $updatesDir 'running'
$logDir = Join-Path $dataDir 'logs'
$log = Join-Path $logDir 'update.log'

function Write-UpdateLog([string] $Message) {
    try { [IO.File]::AppendAllText($log, "$(Get-Date -Format o) $Message`r`n") } catch {}
}

function Normalize-VersionPrefix([string] $Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return '' }
    $clean = $Raw.Trim().TrimStart('v', 'V')
    $plusIdx = $clean.IndexOf('+')
    if ($plusIdx -gt 0) { $clean = $clean.Substring(0, $plusIdx) }
    $parts = $clean.Split('.')
    if ($parts.Count -ge 3) {
        return "$($parts[0]).$($parts[1]).$($parts[2])"
    }
    return $clean
}

function Format-QuotedArg([string] $Value) {
    if ($null -eq $Value) { return '""' }
    # Win32/CLR 命令行解析中，结尾连续反斜杠会转义结束引号，必须倍增
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

function Install-JotSetup {
    $expectedSha = $env:JOT_UPDATER_SHA256
    if (-not [string]::IsNullOrWhiteSpace($expectedSha)) {
        $actualSha = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualSha -ne $expectedSha.Trim().ToLowerInvariant()) {
            throw '安装程序 SHA-256 校验失败，已中止升级。'
        }
    }
    $setupLog = Join-Path $logDir 'update-setup.log'
    $cleanAppDir = $appDir.TrimEnd('\', '/')
    if ($cleanAppDir -match '^[A-Za-z]:$') { $cleanAppDir += '\' }
    $arguments = @('--silent', '--dir', (Format-QuotedArg $cleanAppDir), '--no-launch', '--log', (Format-QuotedArg $setupLog))
    $setup = Start-Process -FilePath $installer -WorkingDirectory $updatesDir -ArgumentList $arguments -PassThru
    $setup.WaitForExit()
    Write-UpdateLog "安装程序退出码 $($setup.ExitCode)"
    if ($setup.ExitCode -ne 0) {
        throw "安装程序未能完成更新，退出码 $($setup.ExitCode)。"
    }
    if (-not (Test-Path -LiteralPath $targetExe -PathType Leaf)) {
        throw '安装完成后未找到 Jot.exe。'
    }
    $fvi = [Diagnostics.FileVersionInfo]::GetVersionInfo($targetExe)
    $installedVer = Normalize-VersionPrefix $fvi.ProductVersion
    if (-not $installedVer) {
        $installedVer = "$($fvi.FileMajorPart).$($fvi.FileMinorPart).$($fvi.FileBuildPart)"
    }
    $expectedVer = Normalize-VersionPrefix $env:JOT_UPDATER_VERSION
    if ($installedVer -ne $expectedVer) {
        throw "安装后的版本 ($installedVer) 与目标版本 ($expectedVer) 不一致。"
    }
}

function Install-JotPortable {
    $locked = $null
    for ($i = 0; $i -lt 300; $i++) {
        $locked = Get-Process -Name 'Jot' -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -ieq $targetExe } catch { $false }
        }
        if (-not $locked) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($locked) { throw '便携版文件仍被占用，更新已取消。' }

    # 跨盘符时 Move-Item 无法原子迁移目录，先复制到目标盘同卷临时目录后再同卷原子切换与回滚
    $appRootVol = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($appDir))
    $updatesRootVol = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($updatesDir))
    $sameVolume = [string]::Equals($appRootVol, $updatesRootVol, [StringComparison]::OrdinalIgnoreCase)

    $tempWorkRoot = if ($sameVolume) { $updatesDir } else { Join-Path $appDir '.jot-update-tmp' }
    $stageDir = if ($sameVolume) { $newDir } else { Join-Path $tempWorkRoot 'stage' }
    $rollbackDir = Join-Path $tempWorkRoot 'rollback'
    [void][IO.Directory]::CreateDirectory($rollbackDir)

    $sourceEntries = @(Get-ChildItem -LiteralPath $newDir -Force | Where-Object {
        $_.Name -ine 'data' -and $_.Name -ine 'JournalData' -and $_.Name -ine '.jot-update-tmp'
    })

    if (-not $sameVolume) {
        Write-UpdateLog "检测到跨卷更新 ($updatesRootVol -> $appRootVol)，先暂存至目标同卷目录。"
        if (Test-Path -LiteralPath $stageDir) {
            Remove-Item -LiteralPath $stageDir -Recurse -Force
        }
        [void][IO.Directory]::CreateDirectory($stageDir)
        foreach ($entry in $sourceEntries) {
            Copy-Item -LiteralPath $entry.FullName -Destination (Join-Path $stageDir $entry.Name) -Recurse -Force
        }
        $packageEntries = @(Get-ChildItem -LiteralPath $stageDir -Force)
    } else {
        $packageEntries = $sourceEntries
    }

    $applied = @()
    $swapping = $false
    try {
        foreach ($entry in $packageEntries) {
            $target = Join-Path $appDir $entry.Name
            if (Test-Path -LiteralPath $target) {
                Move-Item -LiteralPath $target -Destination (Join-Path $rollbackDir $entry.Name)
            }
        }
        $swapping = $true
        foreach ($entry in $packageEntries) {
            $target = Join-Path $appDir $entry.Name
            Move-Item -LiteralPath $entry.FullName -Destination $target
            $applied += $target
        }
    } catch {
        if ($swapping) {
            foreach ($target in $applied) {
                Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        if (Test-Path -LiteralPath $rollbackDir) {
            Get-ChildItem -LiteralPath $rollbackDir -Force | ForEach-Object {
                Move-Item -LiteralPath $_.FullName -Destination (Join-Path $appDir $_.Name) -Force
            }
        }
        throw
    }

    Remove-Item -LiteralPath $rollbackDir -Recurse -Force -ErrorAction SilentlyContinue
    if (-not $sameVolume -and (Test-Path -LiteralPath $tempWorkRoot)) {
        Remove-Item -LiteralPath $tempWorkRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 双方握手确认之前不触碰任何安装文件
$parent = Get-Process -Id ([int]$env:JOT_UPDATER_PID)
$null = $parent.Handle
if (-not (Test-Path -LiteralPath $targetExe -PathType Leaf)) { exit 2 }
if ($installer) {
    if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { exit 3 }
} elseif (-not $newDir -or -not (Test-Path -LiteralPath (Join-Path $newDir 'Jot.exe') -PathType Leaf)) {
    exit 4
}

[void][IO.Directory]::CreateDirectory($logDir)
$lock = [IO.File]::Open((Join-Path $updatesDir 'worker.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
[IO.File]::WriteAllText($log, "$(Get-Date -Format o) 更新助手已启动，目标版本 $env:JOT_UPDATER_VERSION`r`n")
[IO.File]::WriteAllText($ready, [string]$PID)

for ($i = 0; $i -lt 600; $i++) {
    if ([IO.File]::Exists($running) -and [IO.File]::ReadAllText($running).Trim() -eq [string]$PID) { break }
    if (-not [IO.File]::Exists($ready) -and -not [IO.File]::Exists($running)) { exit 5 }
    Start-Sleep -Milliseconds 50
}
if ($i -eq 600) { exit 6 }

try {
    if (-not $parent.WaitForExit(60000)) { throw 'Jot 仍未退出，更新已取消。' }
    Write-UpdateLog '主程序已退出，开始更新。'
    if ($installer) {
        Install-JotSetup
    } else {
        Install-JotPortable
    }
    Write-UpdateLog '更新完成，重新启动 Jot。'
} catch {
    Write-UpdateLog "更新失败：$_"
    try { [IO.File]::WriteAllText((Join-Path $updatesDir 'failed'), [string]$_) } catch {}
} finally {
    Remove-Item -LiteralPath $running -Force -ErrorAction SilentlyContinue
    $lock.Dispose()
}

try {
    Start-Process -FilePath $targetExe -WorkingDirectory $appDir
} catch {
    Write-UpdateLog "重新启动失败：$_"
    Add-Type -AssemblyName System.Windows.Forms
    [void][System.Windows.Forms.MessageBox]::Show("未能重新打开 Jot。请手动启动，或从发布页下载并覆盖安装。日志位置：$log", 'Jot 更新')
}
