#Requires -Version 7.0
# 只核对窗口至单实例注销的固定阶段。不得把诊断报告中的异常正文写到控制台。
function Read-MamboLifetime([string]$Path) {
    $report = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    $steps = @('ShutdownStarted','BackendClosed','ShellDisposed','ServicesDisposed','WindowClosed',
        'WindowHooksDisposed','ApplicationStartReturned','InstanceKeyRemoved')
    $index = 0
    $last = $null
    foreach ($stage in $report.Stages) {
        if ($index -lt $steps.Length -and $stage -ceq $steps[$index]) {
            $last = $steps[$index]
            $index++
        }
    }
    [pscustomobject]@{
        LastStage = $last
        Passed = $index -eq $steps.Length -and $report.ErrorKind -ceq '' -and $report.HResult -ceq ''
    }
}
