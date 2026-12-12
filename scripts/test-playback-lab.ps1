#Requires -Version 7.0
[CmdletBinding()]
param([string]$SamplePath, [switch]$Aot, [switch]$NoBuild, [string]$AppDirectory, [switch]$Stress)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
if (-not $SamplePath) { $SamplePath = Join-Path $repoRoot 'artifacts/samples/jellyfin-4k-hevc-hdr10.mp4' }
$SamplePath = [IO.Path]::GetFullPath($SamplePath)
if (-not (Test-Path -LiteralPath $SamplePath -PathType Leaf)) { throw '本地测试样片不存在。' }
if (-not $Aot -and -not $NoBuild -and -not $AppDirectory) {
    & dotnet build (Join-Path $repoRoot 'src/Mambo.App/Mambo.App.csproj') -p:Platform=x64 --no-restore -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw '播放验证程序构建失败。' }
}
. (Join-Path $PSScriptRoot 'resolve-app-dir.ps1')
$outputRoot = Resolve-MamboAppDirectory -AppDirectory $AppDirectory -Aot:$Aot
$executable = Join-Path $outputRoot 'Mambo.exe'
$kind = if ($Aot) { 'aot' } else { 'debug' }
if ($AppDirectory) { $kind = 'release' }
if ($Stress) { $kind += '-switches' }
$reportPath = Join-Path $repoRoot "artifacts/p3-playback-$kind.json"
$reportStamp = if (Test-Path -LiteralPath $reportPath) { (Get-Item -LiteralPath $reportPath).LastWriteTimeUtc } else { [DateTime]::MinValue }
$previousSample = $env:MAMBO_PLAYBACK_LAB_SAMPLE
$previousReport = $env:MAMBO_PLAYBACK_LAB_REPORT
$previousFake = $env:MAMBO_FAKE
$previousStress = $env:MAMBO_PLAYBACK_LAB_STRESS
$process = $null
try {
    $env:MAMBO_PLAYBACK_LAB_SAMPLE = $SamplePath
    $env:MAMBO_PLAYBACK_LAB_REPORT = $reportPath
    $env:MAMBO_FAKE = $null
    $env:MAMBO_PLAYBACK_LAB_STRESS = if ($Stress) { '1' } else { $null }
    $process = Start-Process -FilePath $executable -ArgumentList @('--video-lab', '--p3-smoke') -WorkingDirectory $repoRoot -WindowStyle Hidden -PassThru
    $null = $process.Handle
    $timeout = if ($Stress) { 360 } else { 60 }
    if (-not $process.WaitForExit($timeout * 1000)) { throw "播放验证超过 $timeout 秒。" }
    if ($process.ExitCode -ne 0) { throw "播放验证进程失败，退出码 $($process.ExitCode)。" }
    if (-not (Test-Path -LiteralPath $reportPath) -or (Get-Item -LiteralPath $reportPath).LastWriteTimeUtc -le $reportStamp) { throw '播放验证没有写出新报告。' }
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if (-not $report.Passed) { throw "播放验证未通过（$($report.Stage)，$($report.ErrorKind)，$($report.HResult)）。" }
    if ($Stress) {
        if ($report.CompletedSwitches -ne 200 -or $report.SwitchResources.Count -ne 6 -or
            $report.SwitchResources[-1].Cycle -ne 200) { throw '未完成同一引擎 200 次切集资源采样，请确认诊断包版本。' }
        $report.SwitchResources | Select-Object Cycle,Handles,Threads,@{Name='PrivateMiB';Expression={[math]::Round($_.PrivateBytes / 1MB, 1)}},
            @{Name='Section';Expression={$_.HandleTypes.Section}},@{Name='Mutant';Expression={$_.HandleTypes.Mutant}}
    }
    Write-Host "真实播放 / 连播 / 上报 / 画面解绑通过：$reportPath"
} finally {
    try {
        if ($process -and -not $process.HasExited) { $process.Kill($false); $null = $process.WaitForExit(5000) }
    } finally {
        try { if ($process) { $process.Dispose() } }
        finally {
            $env:MAMBO_PLAYBACK_LAB_SAMPLE = $previousSample
            $env:MAMBO_PLAYBACK_LAB_REPORT = $previousReport
            $env:MAMBO_FAKE = $previousFake
            $env:MAMBO_PLAYBACK_LAB_STRESS = $previousStress
        }
    }
}
