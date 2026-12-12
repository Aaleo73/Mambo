#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('All', 'Images', 'Sessions', 'Native', 'Gpu', 'Quality')]
    [string]$Suite = 'All',
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = New-Item -ItemType Directory -Path (Join-Path $root ('artifacts/media-diagnostics/' + [Guid]::NewGuid().ToString('N')))
Write-Host "诊断输出目录 $($output.FullName)"

function Invoke-MamboDiagnostic {
    param([string]$Name, [string]$Project, [string]$Variable, [string]$Value, [string[]]$Filter)
    if ($Suite -ne 'All' -and $Suite -ne $Name) { return }
    $path = Join-Path $root "tests/$Project/$Project.csproj"
    $previous = [Environment]::GetEnvironmentVariable($Variable)
    try {
        [Environment]::SetEnvironmentVariable($Variable, $Value)
        $options = if ($NoBuild) { @('--no-build', '--no-restore') }
        $minimum = if ($Name -eq 'Gpu') { 27 } else { 1 }
        dotnet test --project $path @options @Filter --fail-skips on --minimum-expected-tests $minimum
        if ($LASTEXITCODE -ne 0) { throw "$Name 诊断失败或存在未运行的用例。" }
    } finally {
        [Environment]::SetEnvironmentVariable($Variable, $previous)
    }
}

Invoke-MamboDiagnostic Images Mambo.Core.Tests MAMBO_IMAGE_PERF_REPORT $output.FullName @('--filter-method', '*.MeasuresLoopbackImageDeliveryPersistenceAndTrim')
Invoke-MamboDiagnostic Sessions Mambo.Core.Tests MAMBO_SESSION_REPORT (Join-Path $output 'sessions.csv') @('--filter-method', '*.SwitchesRetainOnlyCurrentAndPrefetchedEntries')
Invoke-MamboDiagnostic Sessions Mambo.Core.Tests MAMBO_SUBTITLE_REPORT (Join-Path $output 'subtitles.csv') @('--filter-method', '*.FirstExternalSubtitleIsUsableWhileNextIsPendingAndManualOffSurvives')
Invoke-MamboDiagnostic Native Mambo.Player.Tests MAMBO_NATIVE_LIFECYCLE_REPORT (Join-Path $output 'handles.csv') @('--filter-method', '*.MeasuresHandlesOverTwentyNativeLifetimes')
Invoke-MamboDiagnostic Gpu Mambo.Player.Tests MAMBO_TEST_GPU '1' @('--filter-class', '*.VideoQualityGpuTests')
Invoke-MamboDiagnostic Quality Mambo.Player.Tests MAMBO_QUALITY_REPORT $output.FullName @('--filter-class', '*.VideoQualityMeasurementTests')
