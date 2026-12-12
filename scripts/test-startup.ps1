#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$AppDirectory,
    [ValidateRange(1, 20)][int]$Runs = 3,
    [switch]$Aot,
    [switch]$MeasureContinueNetwork
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'resolve-app-dir.ps1')
. (Join-Path $PSScriptRoot 'check-lifetime.ps1')
$startupRepository = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$startupRunRoot = Join-Path $startupRepository ('artifacts/startup-validation/' + [Guid]::NewGuid().ToString('N'))
$startupOldFake = $env:MAMBO_FAKE
$startupOldReport = $env:MAMBO_STARTUP_REPORT
$startupRecords = [Collections.Generic.List[object]]::new()
$startupSummary = [ordered]@{
    schemaVersion = 3
    runId = Split-Path $startupRunRoot -Leaf
    status = 'NotRun'
    reason = $null
    scope = '每轮为新进程、当前 Windows 账号与已有查询快照；不清空操作系统文件缓存，不输出账号身份或内容。'
    startedUtc = [DateTimeOffset]::UtcNow
    completedUtc = $null
    runsRequested = $Runs
    completedRuns = 0
    measuredRuns = 0
    unsupportedRuns = 0
    failedRuns = 0
    targetFailureRuns = 0
    windowTargetMilliseconds = 600
    cachedHomeTargetMilliseconds = 800
    results = @()
}
$startupArguments = @('--startup-smoke')
if ($MeasureContinueNetwork) {
    $startupArguments += '--startup-continue-network'
    $startupSummary.schemaVersion = 4
    $startupSummary.scope += ' 续播行主动联网或共享在途刷新，记录自进程创建到该行收到新数据的时间，空结果单列。'
}

function Assert-StartupRepositoryPath([string]$Path) {
    if ($Path -match '[\x00-\x1f"]') { throw '启动验收路径无效。' }
    $absolute = [IO.Path]::GetFullPath($Path)
    $boundary = $startupRepository.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $absolute.StartsWith($boundary, [StringComparison]::OrdinalIgnoreCase)) { throw '启动验收路径必须位于本仓库内。' }
    $current = $absolute
    while ($current) {
        if ((Test-Path -LiteralPath $current) -and
            ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw '启动验收不接受重解析点路径。' }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }
        $current = $parent
    }
    return $absolute
}

function Read-StartupNumber($Value) {
    $number = 0L
    if (-not [long]::TryParse([string]$Value, [Globalization.NumberStyles]::Integer, [Globalization.CultureInfo]::InvariantCulture, [ref]$number) -or $number -lt 0) {
        throw [FormatException]::new('启动报告数字字段无效。')
    }
    return $number
}

function Read-StartupReport([string]$Path, $Record) {
    # Read only the explicit diagnostic report. Never read credentials, cache contents or logs.
    $report = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    $expectedSchema = if ($MeasureContinueNetwork) { 5 } else { 4 }
    if ($report.SchemaVersion -ne $expectedSchema -or $report.Status -notin @('Measured', 'Unsupported', 'Failed') -or
        $report.Reason -notmatch '^(?:[A-Za-z][A-Za-z0-9_.]{0,95})?$') {
        throw [FormatException]::new('启动报告状态字段无效。')
    }
    $Record.Reason = [string]$report.Reason
    $Record.Status = $Record.TargetResult = [string]$report.Status
    foreach ($key in 'WindowLoadedMilliseconds','HomeContentMilliseconds','HomePagesCreated',
            'VisibleHomeCardsAtFirstContent','RestoredHomeCardsVisibleAtFirstContent') {
        $Record[$key] = Read-StartupNumber $report.$key
    }
    if ($MeasureContinueNetwork) {
        $network = $report.ContinueNetwork
        $status = $network.Status
        $time = Read-StartupNumber $network.Milliseconds
        $count = Read-StartupNumber $network.ItemCount
        if ($status -isnot [string] -or $status -cnotin @('Ready','Empty','Failed','TimedOut','Unavailable') -or
            (($status -cin @('Ready','Empty')) -ne ($time -gt 0)) -or (($status -ceq 'Ready') -ne ($count -gt 0)) -or
            $count -gt 16 -or $time -gt 45000) {
            throw [FormatException]::new('续播联网状态、时间或结果数量不一致。')
        }
        $Record.ContinueNetworkStatus = $status
        $Record.ContinueNetworkMilliseconds = $time
        $Record.ContinueNetworkItemCount = $count
    }
    if ($Record.Status -ne 'Measured') { return }
    if ($Record.WindowLoadedMilliseconds -eq 0 -or $Record.WindowLoadedMilliseconds -gt $Record.HomeContentMilliseconds -or
        $Record.HomePagesCreated -ne 1 -or $Record.RestoredHomeCardsVisibleAtFirstContent -gt $Record.VisibleHomeCardsAtFirstContent) {
        throw [FormatException]::new('首屏时间、首页构造次数或可见卡片计数不一致。')
    }
    # 兼容尚无分段计时的诊断包。仅复制固定阶段的差值，不透传任意字段。
    if ($report.PSObject.Properties['MilestonesMilliseconds']) {
        $milestones = $report.MilestonesMilliseconds
        $durations = [ordered]@{}
        $previous = 0L
        $stages = @('Entry','BeforeXaml','XamlStarted','Launched','ServicesBuilt','BackendCreated','WindowCreated','BeforeSession')
        $shellStages = @('BeforeShell','ShellCreated','ContentAttached')
        $frameStages = @('BeforeCustomFrame','CustomFrameReady')
        # 旧包在创建外壳之前配置标题栏。按固定标记区分顺序，不能靠时间排序掩盖异常。
        if ($milestones.PSObject.Properties['BeforeBackdrop']) {
            $stages += $shellStages + 'BeforeBackdrop' + $frameStages
        } else {
            $stages += $frameStages + $shellStages
        }
        $stages += 'ChromeAttached','BeforeActivate'
        foreach ($name in $stages) {
            $time = Read-StartupNumber $milestones.$name
            if ($time -lt $previous -or $time -gt $Record.WindowLoadedMilliseconds) {
                throw [FormatException]::new('启动阶段时间顺序无效。')
            }
            $durations[$name] = $time - $previous
            $previous = $time
        }
        # 保留原有边框总耗时，只有带细分标记的诊断包才输出三个调用的耗时。
        if ($milestones.PSObject.Properties['PresenterCreated'] -or $milestones.PSObject.Properties['PresenterConfigured']) {
            $start = Read-StartupNumber $milestones.BeforeCustomFrame
            $created = Read-StartupNumber $milestones.PresenterCreated
            $configured = Read-StartupNumber $milestones.PresenterConfigured
            $ready = Read-StartupNumber $milestones.CustomFrameReady
            if ($start -gt $created -or $created -gt $configured -or $configured -gt $ready) {
                throw [FormatException]::new('窗口呈现器阶段时间顺序无效。')
            }
            $Record.PresenterMilliseconds = [ordered]@{
                Create = $created - $start
                SetBorderAndTitleBar = $configured - $created
                SetPresenter = $ready - $configured
            }
        }
        # Loaded 可能在 Activate 返回之前触发。以发起激活为起点，始终量到原有 Loaded 回调。
        $durations.ActivateToLoaded = $Record.WindowLoadedMilliseconds - $previous
        $durations.LoadedToHome = $Record.HomeContentMilliseconds - $Record.WindowLoadedMilliseconds
        $Record.StageMilliseconds = $durations
    }
    $Record.WindowTargetMet = $Record.WindowLoadedMilliseconds -le $startupSummary.windowTargetMilliseconds
    $Record.CachedHomeTargetMet = $Record.RestoredHomeCardsVisibleAtFirstContent -gt 0 -and
        $Record.HomeContentMilliseconds -le $startupSummary.cachedHomeTargetMilliseconds
    $Record.TargetResult = if ($Record.WindowTargetMet -and $Record.CachedHomeTargetMet) { 'Passed' } else { 'ResultsFailed' }
    if ($MeasureContinueNetwork -and $Record.ContinueNetworkStatus -notin @('Ready','Empty')) {
        $Record.Status = $Record.TargetResult = 'Failed'
        $Record.Reason = 'ContinueNetwork.' + $Record.ContinueNetworkStatus
    }
}

try {
    if (-not $IsWindows) { throw '启动验收需要 Windows。' }
    $AppDirectory = Resolve-MamboAppDirectory -AppDirectory $AppDirectory -Aot:$Aot
    $startupExecutable = Assert-StartupRepositoryPath (Join-Path $AppDirectory 'Mambo.exe')
    # 本项目的 Debug 同样禁用动态代码。检查输出目录，避免把托管启动器当成 AOT。
    if ($Aot -and (Test-Path -LiteralPath (Join-Path $AppDirectory 'Mambo.dll'))) {
        throw [FormatException]::new('请为 -Aot 指定独立的 Native AOT 发布目录。')
    }
    $startupRunRoot = Assert-StartupRepositoryPath $startupRunRoot
    if (Test-Path -LiteralPath $startupRunRoot) { throw '启动验收轮次目录已存在。' }
    [IO.Directory]::CreateDirectory($startupRunRoot) | Out-Null
    $env:MAMBO_FAKE = $null

    for ($run = 1; $run -le $Runs; $run++) {
        $reportPath = Assert-StartupRepositoryPath (Join-Path $startupRunRoot "run$run.json")
        $record = [ordered]@{
            Run = $run
            Status = 'Failed'
            Reason = 'ReportNotWritten'
            TargetResult = 'Failed'
            WindowLoadedMilliseconds = 0L
            HomeContentMilliseconds = 0L
            RestoredHomeCardsVisibleAtFirstContent = 0L
            VisibleHomeCardsAtFirstContent = $null
            HomePagesCreated = $null
            LastLifetimeStage = $null
            WindowTargetMet = $false
            CachedHomeTargetMet = $false
            ProcessId = $null
            ProcessExited = $false
            ProcessExitCode = $null
            ForcedCleanup = $false
        }
        $process = $null
        $stage = 'ProcessStart'
        try {
            $env:MAMBO_STARTUP_REPORT = $reportPath
            $process = Start-Process -FilePath $startupExecutable -ArgumentList $startupArguments -WorkingDirectory $AppDirectory -WindowStyle Hidden -PassThru
            # Retain this launch's exact handle; no lookup, name scan or tree termination.
            $null = $process.Handle
            $record.ProcessId = $process.Id
            $stage = 'ProcessWait'
            if (-not $process.WaitForExit(45000)) { throw [TimeoutException]::new('启动验收进程超时。') }
            $record.ProcessExited = $true
            $record.ProcessExitCode = $process.ExitCode
            $lifetimePath = Assert-StartupRepositoryPath ([IO.Path]::ChangeExtension($reportPath, '.lifetime.json'))
            $lifetime = $null
            if (Test-Path -LiteralPath $lifetimePath -PathType Leaf) {
                $stage = 'LifetimeRead'
                $lifetime = Read-MamboLifetime $lifetimePath
                $record.LastLifetimeStage = $lifetime.LastStage
            }
            $stage = 'ReportRead'
            if (-not (Test-Path -LiteralPath $reportPath -PathType Leaf)) { throw [IO.FileNotFoundException]::new('启动验收未生成报告。') }
            $null = Assert-StartupRepositoryPath $reportPath
            Read-StartupReport $reportPath $record
            if ($record.Status -ne 'Failed' -and ($null -eq $lifetime -or -not $lifetime.Passed)) {
                $record.Status = 'Failed'; $record.TargetResult = 'Failed'; $record.Reason = 'ShutdownTraceIncomplete'
            }
            if ($process.ExitCode -ne 0) { $record.Status = 'Failed'; $record.TargetResult = 'Failed'; $record.Reason = 'ProcessExitNonZero' }
        }
        catch {
            $record.Status = 'Failed'
            $record.TargetResult = 'Failed'
            # Fixed stage/type values cannot reveal a private exception message or stack.
            $record.Reason = $stage + '.' + $_.Exception.GetType().Name
        }
        finally {
            try {
                if ($process -and -not $process.HasExited) {
                    if (-not ([IO.Path]::GetFullPath($process.MainModule.FileName)).Equals($startupExecutable, [StringComparison]::OrdinalIgnoreCase)) {
                        throw [InvalidOperationException]::new('本轮进程身份无法确认。')
                    }
                    $process.Kill($false)
                    $record.ForcedCleanup = $true
                    $record.ProcessExited = $process.WaitForExit(5000)
                    if ($record.ProcessExited) { $record.ProcessExitCode = $process.ExitCode }
                    $record.Status = 'Failed'
                    $record.TargetResult = 'Failed'
                    $record.Reason = 'ProcessWait.TimeoutForcedCleanup'
                }
            }
            catch {
                $record.Status = 'Failed'
                $record.TargetResult = 'Failed'
                $record.Reason = 'OwnedProcessCleanupFailed'
            }
            finally {
                if ($process) { $process.Dispose() }
                $startupRecords.Add($record)
            }
        }
        if ($record.Status -eq 'Measured' -or ($MeasureContinueNetwork -and $record.Reason -like 'ContinueNetwork.*')) {
            Write-Host "启动采样 $run/$Runs：窗口 $($record.WindowLoadedMilliseconds)ms；首页 $($record.HomeContentMilliseconds)ms；可见缓存卡片 $($record.RestoredHomeCardsVisibleAtFirstContent)；目标结果 $($record.TargetResult)"
        }
        else { Write-Host "启动采样 $run/$Runs：$($record.Status) / $($record.Reason)；缓存首页目标未完成测量。" }
        if ($record.Contains('StageMilliseconds')) {
            $stages = $record.StageMilliseconds
            Write-Host "首窗分段 $run/$Runs  边框 $($stages.CustomFrameReady)ms  外壳 $($stages.ShellCreated)ms  激活至加载 $($stages.ActivateToLoaded)ms"
        }
        if ($record.Contains('PresenterMilliseconds')) {
            $presenter = $record.PresenterMilliseconds
            Write-Host "窗口呈现器 $run/$Runs  创建 $($presenter.Create)ms  设置边框与标题栏 $($presenter.SetBorderAndTitleBar)ms  应用 $($presenter.SetPresenter)ms"
        }
        if ($MeasureContinueNetwork -and $record.Contains('ContinueNetworkStatus')) {
            Write-Host "续播联网 $run/$Runs  $($record.ContinueNetworkStatus)  $($record.ContinueNetworkMilliseconds)ms  $($record.ContinueNetworkItemCount) 项"
        }
    }

    $startupSummary.completedRuns = $startupRecords.Count
    $startupSummary.measuredRuns = @($startupRecords | Where-Object { $_.Status -eq 'Measured' }).Count
    $startupSummary.unsupportedRuns = @($startupRecords | Where-Object { $_.Status -eq 'Unsupported' }).Count
    $startupSummary.failedRuns = @($startupRecords | Where-Object { $_.Status -eq 'Failed' }).Count
    $startupSummary.targetFailureRuns = @($startupRecords | Where-Object { $_.TargetResult -eq 'ResultsFailed' }).Count
    $startupSummary.results = @($startupRecords.ToArray())
    $startupSummary.status = if ($startupSummary.failedRuns -gt 0) { 'Failed' }
        elseif ($startupSummary.targetFailureRuns -gt 0) { 'ResultsFailed' }
        elseif ($startupSummary.unsupportedRuns -gt 0) { 'Unsupported' }
        elseif ($startupSummary.measuredRuns -eq $Runs) { 'Passed' }
        else { 'Failed' }
    $startupSummary.reason = switch ($startupSummary.status) {
        'Failed' { 'AtLeastOneRunFailed' }
        'ResultsFailed' { 'AtLeastOneStartupTargetMissed' }
        'Unsupported' { 'CachedStartupNotMeasuredForEveryRun' }
        default { $null }
    }
}
catch {
    $startupSummary.status = 'Failed'
    $startupSummary.reason = 'Script.' + $_.Exception.GetType().Name
    $startupSummary.completedRuns = $startupRecords.Count
    $startupSummary.results = @($startupRecords.ToArray())
}
finally {
    $env:MAMBO_FAKE = $startupOldFake
    $env:MAMBO_STARTUP_REPORT = $startupOldReport
    $startupSummary.completedUtc = [DateTimeOffset]::UtcNow
    if (Test-Path -LiteralPath $startupRunRoot -PathType Container) {
        $summaryPath = Assert-StartupRepositoryPath (Join-Path $startupRunRoot 'summary.json')
        $startupSummary | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $summaryPath -Encoding utf8NoBOM
    }
    $startupSummary | ConvertTo-Json -Depth 7
    Write-Host "启动验收状态：$($startupSummary.status)；数字报告：$startupRunRoot"
}

if ($startupSummary.status -ne 'Passed') { throw "启动验收未通过：$($startupSummary.status) / $($startupSummary.reason)。" }
