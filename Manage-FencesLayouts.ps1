[CmdletBinding()]
param(
    [ValidateSet('Install','Update','Status','PreviewRows','Disable','Test')][string]$Action = 'Status',
    [string]$ReferenceLayout
)

$ErrorActionPreference = 'Stop'
$installDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FencesPrimaryLayouts'
$exe = Join-Path $installDir 'FencesPrimaryLayouts.exe'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runName = 'FencesPrimaryLayouts'
$runValue = '"' + $exe + '" --watch'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$sourceDir = Join-Path $PSScriptRoot 'src'
$sources = @('Layout.cs','Desktop.cs','IconRows.cs','Watcher.cs') | ForEach-Object { Join-Path $sourceDir $_ }
$manifest = Join-Path $sourceDir 'primary.manifest'

function Get-LayoutWatcher {
    Get-Process -Name 'FencesPrimaryLayouts' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $exe -and $_.SessionId -eq (Get-Process -Id $PID).SessionId }
}

function Stop-LayoutWatcher {
    $running = @(Get-LayoutWatcher)
    if ($running.Count -gt 0) {
        & $exe --stop | Out-Host
        foreach ($p in $running) {
            if (-not $p.WaitForExit(15000)) { throw "The layout watcher is still finishing a restore." }
        }
    }
}

function Get-StartupValue {
    (Get-ItemProperty -LiteralPath $runKey -Name $runName -ErrorAction SilentlyContinue).$runName
}

if ($Action -eq 'Test') {
    $testExe = Join-Path ([IO.Path]::GetTempPath()) ('FencesGeometry-' + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        & $csc /nologo /optimize+ /target:exe /main:FencesPrimary.LayoutTests "/out:$testExe" /r:System.Drawing.dll /r:System.Windows.Forms.dll @sources (Join-Path $PSScriptRoot 'tests/LayoutTests.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
        & $testExe
        if ($LASTEXITCODE -ne 0) { throw 'Geometry checks failed.' }
    } finally { if ([IO.File]::Exists($testExe)) { [IO.File]::Delete($testExe) } }
    return
}

if ($Action -eq 'PreviewRows') {
    $preview = Join-Path ([IO.Path]::GetTempPath()) ('FencesRows-' + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        & $csc /nologo /optimize+ /target:exe /platform:x64 "/win32manifest:$manifest" "/out:$preview" /r:System.Drawing.dll /r:System.Windows.Forms.dll @sources
        if ($LASTEXITCODE -ne 0) { throw 'Preview build failed.' }
        & $preview --preview-rows
        if ($LASTEXITCODE -ne 0) { throw 'Preview failed.' }
    } finally { if ([IO.File]::Exists($preview)) { [IO.File]::Delete($preview) } }
    return
}

if ($Action -eq 'Status') {
    [pscustomobject]@{ Installed = (Test-Path -LiteralPath $exe); AtLogon = ((Get-StartupValue) -eq $runValue)
        Running = (@(Get-LayoutWatcher).Count -gt 0); ProfileDirectory = (Join-Path $installDir 'profiles') } | Format-List
    if (Test-Path -LiteralPath $exe) { & $exe --inspect | Out-Host }
    return
}

$previousRun = Get-StartupValue
if ($previousRun -and $previousRun -ne $runValue) { throw "A different startup entry already uses $runName." }
if ($Action -eq 'Disable') {
    if ($previousRun -eq $runValue) { Remove-ItemProperty -LiteralPath $runKey -Name $runName }
    Stop-LayoutWatcher
    Write-Output "Disabled. Your layouts are in $installDir"
    return
}

$vendor = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Stardock\Fences\Fences.exe'
if (-not (Test-Path -LiteralPath $vendor) -or (Get-Item -LiteralPath $vendor).VersionInfo.FileMajorPart -ne 3) {
    throw 'This helper requires the installed Stardock Fences 3.'
}
[IO.Directory]::CreateDirectory($installDir) | Out-Null
$stage = Join-Path $installDir ('build-' + [guid]::NewGuid().ToString('N') + '.exe')
if ($Action -eq 'Update') {
    if (-not [IO.File]::Exists($exe)) { throw 'Install the per-user layout helper first.' }
    $activeBefore = @(Get-LayoutWatcher).Count -gt 0
    $shouldRun = $activeBefore -or ($previousRun -eq $runValue)
    $copy = Join-Path $installDir ('before-layout-update-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
    $priorExe = Join-Path $copy 'FencesPrimaryLayouts.exe'
    $saved = Join-Path $copy 'profiles'
    $profiles = Join-Path $installDir 'profiles'
    $swapped = $false
    $stopped = $false
    try {
        & $csc /nologo /optimize+ /target:winexe /platform:x64 "/win32manifest:$manifest" "/out:$stage" /r:System.Drawing.dll /r:System.Windows.Forms.dll @sources
        if ($LASTEXITCODE -ne 0) { throw 'Updated helper build failed.' }
        [IO.Directory]::CreateDirectory($saved) | Out-Null
        Stop-LayoutWatcher
        $stopped = $true
        foreach ($f in Get-ChildItem -LiteralPath $profiles -File -Filter '*.xml') {
            [IO.File]::Copy($f.FullName, (Join-Path $saved $f.Name))
        }
        foreach ($section in 'Groups','Settings') {
            $regFile = Join-Path $copy ($section + '.reg')
            & reg.exe export "HKCU\Software\Stardock\Fences\$section" $regFile /y | Out-Null
            if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $regFile).Length -lt 100) { throw "Backup failed: $section" }
        }
        # Both paths are inside this helper's fixed per-user directory. ReplaceFile also
        # captures the previous helper executable in case the new process cannot start.
        [IO.File]::Replace($stage, $exe, $priorExe)
        $swapped = $true
        if ($shouldRun) {
            $process = Start-Process -FilePath $exe -ArgumentList '--watch' -WindowStyle Hidden -PassThru
            if ($process.WaitForExit(6500)) { throw "Updated watcher exited with code $($process.ExitCode)." }
            Write-Output "Updated watcher running (PID $($process.Id))."
        }
        Write-Output "Backup: $copy"
    } catch {
        if ($swapped) {
            Stop-LayoutWatcher
            [IO.File]::Replace($priorExe, $exe, (Join-Path $copy 'failed-update.exe'))
            foreach ($f in Get-ChildItem -LiteralPath $saved -File -Filter '*.xml') {
                [IO.File]::Copy($f.FullName, (Join-Path $profiles $f.Name), $true)
            }
        }
        if ($stopped -and $activeBefore -and -not @(Get-LayoutWatcher).Count) {
            Start-Process -FilePath $exe -ArgumentList '--watch' -WindowStyle Hidden
        }
        throw
    } finally { if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) } }
    return
}
$backup = Join-Path $installDir 'before-install'
$newBinary = $false
$started = $false
$settingsKey = 'HKCU:\Software\Stardock\Fences\Settings'
try {
    $enabled = (Get-ItemProperty -LiteralPath $settingsKey -Name 'StoreGroupDataPerResolution').StoreGroupDataPerResolution
    if ($enabled -ne 1) { throw 'Enable per-resolution storage in Fences first.' }
    $newInstall = -not [IO.File]::Exists($exe)
    if ($newInstall) {
        & $csc /nologo /optimize+ /target:winexe /platform:x64 "/win32manifest:$manifest" "/out:$stage" /r:System.Drawing.dll /r:System.Windows.Forms.dll @sources
        if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    }
    [IO.Directory]::CreateDirectory($backup) | Out-Null
    foreach ($section in 'Groups','Settings') {
        $dest = Join-Path $backup ($section + '.reg')
        if (-not [IO.File]::Exists($dest)) {
            $tempBackup = $dest + '.tmp'
            & reg.exe export "HKCU\Software\Stardock\Fences\$section" $tempBackup /y | Out-Null
            if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $tempBackup).Length -lt 100) { throw "Backup failed: $section" }
            [IO.File]::Move($tempBackup, $dest)
        }
    }
    $initExe = if ($newInstall) { $stage } else { $exe }
    $initArgs = @('--init')
    if ($ReferenceLayout) { $initArgs += (Resolve-Path -LiteralPath $ReferenceLayout).Path }
    & $initExe @initArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Could not capture the original layout. See layout.log.' }
    if ($newInstall) {
        [IO.File]::Move($stage, $exe)
        $newBinary = $true
    }
    New-ItemProperty -LiteralPath $runKey -Name $runName -Value $runValue -PropertyType String -Force | Out-Null
    $process = Get-LayoutWatcher | Select-Object -First 1
    if (-not $process) {
        $process = Start-Process -FilePath $exe -ArgumentList '--watch' -WindowStyle Hidden -PassThru
        $started = $true
        if ($process.WaitForExit(5500)) { throw "The watcher exited with code $($process.ExitCode)." }
    }
    Write-Output "Running (PID $($process.Id)). Initial Fences backup: $backup"
} catch {
    if ($started) { Stop-LayoutWatcher }
    if (-not $previousRun -and (Get-StartupValue) -eq $runValue) { Remove-ItemProperty -LiteralPath $runKey -Name $runName }
    if ($newBinary) { [IO.File]::Delete($exe) }
    throw
} finally { if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) } }
