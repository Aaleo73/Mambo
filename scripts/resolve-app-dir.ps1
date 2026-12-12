#Requires -Version 7.0
Set-StrictMode -Version Latest

function Resolve-MamboAppDirectory {
    [CmdletBinding()]
    param([string]$AppDirectory, [switch]$Aot)

    $repository = Split-Path $PSScriptRoot -Parent
    if ($AppDirectory) {
        $directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($AppDirectory)
    } elseif ($Aot) {
        $directory = Join-Path $repository 'publish/aot'
    } else {
        $directory = Join-Path $repository 'src/Mambo.App/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $directory 'Mambo.exe') -PathType Leaf)) {
        throw "找不到诊断程序，请先构建或发布。目标目录：$directory"
    }
    if (-not (Test-Path -LiteralPath (Join-Path $directory 'Windowing/LabWindow.xbf') -PathType Leaf)) {
        throw [InvalidOperationException]::new('需要诊断构建。请使用 Debug，或加 -p:MamboIncludeDiagnostics=true 单独发布到 publish/aot。')
    }
    Write-Host "诊断使用的程序目录：$directory"
    return $directory
}
