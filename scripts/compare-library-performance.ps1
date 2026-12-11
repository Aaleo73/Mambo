#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineDirectory,
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [switch]$FromStartup,
    [string]$ReportPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$runRoot = Join-Path (Split-Path $PSScriptRoot -Parent) "artifacts/library-performance/$([Guid]::NewGuid().ToString('N'))"
[void][IO.Directory]::CreateDirectory($runRoot)
if (-not $ReportPath) { $ReportPath = Join-Path $runRoot 'comparison.json' }
$ReportPath = [IO.Path]::GetFullPath($ReportPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ReportPath))
$windowNames = @('PageBoundary', 'ReturnTwoViewports', 'Top', 'Middle', 'Bottom')
$results = [Collections.Generic.List[object]]::new()
$summary = [ordered]@{
    Status = 'Incomplete'
    Rounds = 5
    NavigationOrigin = if ($FromStartup) { 'Startup' } else { 'LoadedHome' }
    Thresholds = @{ P95IncreaseFraction = 0.10; MinimumP95ToleranceMilliseconds = 1.0; PeakPrivateBytesIncreaseFraction = 0.10 }
    Display = $null
    Measurements = $results
    Windows = [ordered]@{}
    FirstViewportAndPaging = [ordered]@{}
    PeakPrivateBytes = $null
    Failure = $null
}

function Read-PerformanceNumber($Data, [string]$Key, [switch]$Positive) {
    if (-not $Data.Contains($Key) -or $null -eq $Data[$Key] -or
        $Data[$Key] -is [bool] -or $Data[$Key] -is [string]) { throw "测量报告缺少数字 $Key。" }
    $number = [double]$Data[$Key]
    if (-not [double]::IsFinite($number) -or $number -lt 0 -or ($Positive -and $number -eq 0)) {
        throw "测量数字无效 $Key。"
    }
    return $number
}

function Read-Measurement([string]$Path, [int]$Round, [string]$Build) {
    $report = Get-Content -LiteralPath $Path -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
    $data = $report.Performance
    if ($data.NavigationOrigin -ne $summary.NavigationOrigin) { throw '两份程序均需支持选定的导航起点。' }
    if ($report.Passed -ne $true -or $data.Status -ne 'Measured' -or $data.LoadedItems -ne 5000 -or
        $data.FrameTimingSupported -ne $true -or $data.AllItemsLoaded -ne $true) { throw '大库采样不完整。' }
    $display = [ordered]@{}
    foreach ($field in @('ViewportWidth', 'ViewportHeight', 'RasterizationScale', 'RefreshRateHz')) {
        $display[$field] = Read-PerformanceNumber $data $field -Positive
    }
    if ($null -eq $summary.Display) { $summary.Display = $display }
    foreach ($field in $display.Keys) {
        if ($summary.Display[$field] -ne $display[$field]) { throw "显示条件发生变化 $field。" }
    }
    $sample = [ordered]@{ Round = $Round; Build = $Build; Windows = [ordered]@{} }
    foreach ($field in @('PeakPrivateBytes', 'FirstVisibleCardsMilliseconds', 'FirstViewportPosters90Milliseconds',
            'FirstViewportPostersReady', 'FirstViewportPostersExpected', 'AppendedItems', 'OldCardsInspectedOnAppend', 'CardsCreatedOnAppend')) {
        $sample[$field] = Read-PerformanceNumber $data $field
    }
    if ($sample.PeakPrivateBytes -le 0 -or $sample.AppendedItems -le 0 -or $sample.FirstViewportPostersExpected -le 0 -or
        $sample.FirstViewportPostersReady -lt 0.90 * $sample.FirstViewportPostersExpected) { throw '首屏或翻页没有有效样本。' }
    $allWindows = @($data.BrowsingWindows) + @($data.Windows)
    if ($allWindows.Count -ne 5) { throw '报告需要两个自然浏览窗口和三个预载窗口。' }
    foreach ($name in $windowNames) {
        $group = if ($name -in @('PageBoundary', 'ReturnTwoViewports')) { $data.BrowsingWindows } else { $data.Windows }
        $matchesByName = @($group | Where-Object { $_.Name -ceq $name })
        if ($matchesByName.Count -ne 1) { throw "采样窗口缺失或重复 $name。" }
        $window = $matchesByName[0]
        if ($window.FrameTimingSupported -ne $true -or $window.ScrollRangeCovered -ne $true) { throw "滚动采样无效 $name。" }
        if ((Read-PerformanceNumber $window 'SampleCount') -ne 2) { throw "滚动窗口需要在起止位置采集可视树 $name。" }
        $sample.Windows[$name] = [ordered]@{
            P95Milliseconds = Read-PerformanceNumber $window 'P95FrameMilliseconds' -Positive
            PeakPrivateBytes = Read-PerformanceNumber $window 'PeakPrivateBytes' -Positive
            PrivateMemorySampleCount = Read-PerformanceNumber $window 'PrivateMemorySampleCount' -Positive
            IntervalsOverTwoRefreshPeriods = Read-PerformanceNumber $window 'IntervalsOverTwoRefreshPeriods'
        }
    }
    return $sample
}

# Each group contains the five independent process runs for one build. Each frame value is
# already the P95 for one window in one run; frames from different runs are never pooled.
function Compare-Medians([string]$Field, [string]$Window) {
    $comparison = [ordered]@{}
    foreach ($build in @('Baseline', 'Candidate')) {
        $values = @(
            foreach ($sample in $results) {
                if ($sample.Build -ne $build) { continue }
                if ($Window) { $sample.Windows[$Window][$Field] } else { $sample[$Field] }
            }
        )
        $comparison[$build] = ($values | Sort-Object)[2]
    }
    $comparison.Difference = $comparison.Candidate - $comparison.Baseline
    return $comparison
}

$directories = @{ Baseline = $BaselineDirectory; Candidate = $CandidateDirectory }
$activeSample = 'Preflight'
try {
    for ($round = 1; $round -le 5; $round++) {
        $order = if ($round % 2 -eq 1) { 'Baseline', 'Candidate' } else { 'Candidate', 'Baseline' }
        foreach ($build in $order) {
            $activeSample = "$round-$build"
            Write-Host "大库对照采样 $activeSample"
            $samplePath = Join-Path $runRoot "$activeSample.json"
            & (Join-Path $PSScriptRoot 'test-ui-lab.ps1') -Focus Performance -FromStartup:$FromStartup -AppDirectory $directories[$build] -NoBuild -MaxAttempts 1 -ReportPath $samplePath 6>$null
            $results.Add((Read-Measurement $samplePath $round $build))
        }
    }
    $activeSample = 'Comparison'
    $regressed = $false
    foreach ($name in $windowNames) {
        $p95 = Compare-Medians 'P95Milliseconds' $name
        $p95.AllowedIncrease = [Math]::Max($summary.Thresholds.MinimumP95ToleranceMilliseconds, $p95.Baseline * $summary.Thresholds.P95IncreaseFraction)
        $p95.Regressed = $p95.Difference -gt $p95.AllowedIncrease
        $regressed = $regressed -or $p95.Regressed
        $summary.Windows[$name] = [ordered]@{
            P95Milliseconds = $p95
            PeakPrivateBytes = Compare-Medians 'PeakPrivateBytes' $name
            IntervalsOverTwoRefreshPeriods = Compare-Medians 'IntervalsOverTwoRefreshPeriods' $name
        }
    }
    foreach ($field in @('FirstVisibleCardsMilliseconds', 'FirstViewportPosters90Milliseconds', 'AppendedItems',
            'OldCardsInspectedOnAppend', 'CardsCreatedOnAppend')) {
        $summary.FirstViewportAndPaging[$field] = Compare-Medians $field
    }
    $peak = Compare-Medians 'PeakPrivateBytes'
    $peak.AllowedIncrease = $peak.Baseline * $summary.Thresholds.PeakPrivateBytesIncreaseFraction
    $peak.Regressed = $peak.Difference -gt $peak.AllowedIncrease
    $summary.PeakPrivateBytes = $peak
    $summary.Status = if ($regressed -or $peak.Regressed) { 'Regression' } else { 'Passed' }
} catch {
    # Only the failed round and fixed stage are written to the shareable report.
    $summary.Failure = $activeSample
    throw
} finally {
    $summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8
    Write-Host "大库对照结果 $($summary.Status)。报告 $ReportPath"
}
if ($summary.Status -eq 'Regression') { throw '五轮中位数超过大库性能回归阈值。' }
