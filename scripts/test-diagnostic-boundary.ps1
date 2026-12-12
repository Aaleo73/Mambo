#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppDirectory)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'resolve-app-dir.ps1')

$directory = (Resolve-Path -LiteralPath $AppDirectory).Path
$rejected = $false
try { $null = Resolve-MamboAppDirectory -AppDirectory $directory -Aot }
catch [InvalidOperationException] { $rejected = $true }
if (-not $rejected) { throw '诊断脚本接受了正式包。' }

# 即使回归导致程序继续启动，也只允许进入假数据模式。
$previousFake = $env:MAMBO_FAKE
try {
    $env:MAMBO_FAKE = '1'
    foreach ($flag in '--ui-smoke', '--startup-smoke', '--smoke', '--video-lab', '--check-paged-cards', '--native-uia-probe') {
        $launchArgs = if ($flag -eq '--ui-smoke') { @('--fake', $flag) } else { @($flag) }
        $process = Start-Process -FilePath (Join-Path $directory 'Mambo.exe') -ArgumentList $launchArgs -WindowStyle Hidden -PassThru
        try {
            if (-not $process.WaitForExit(10000)) { $process.Kill(); throw "正式包未拒绝 $flag" }
            if ($process.ExitCode -ne 2) { throw "正式包处理 $flag 时返回 $($process.ExitCode)，预期为 2。" }
        } finally { $process.Dispose() }
    }
} finally { $env:MAMBO_FAKE = $previousFake }
Write-Host '正式包已拒绝全部受测诊断入口。'
