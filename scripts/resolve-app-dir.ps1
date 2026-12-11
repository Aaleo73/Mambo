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
        $releases = Join-Path $repository 'publish/releases'
        if (Test-Path -LiteralPath $releases -PathType Container) {
            $latest = Get-ChildItem -LiteralPath $releases -Directory -Filter app -Depth 2 |
                Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Mambo.exe') -PathType Leaf } |
                Sort-Object LastWriteTimeUtc, FullName -Descending |
                Select-Object -First 1
            if ($latest) { $directory = $latest.FullName }
        }
    } else {
        $directory = Join-Path $repository 'src/Mambo.App/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $directory 'Mambo.exe') -PathType Leaf)) {
        throw "找不到诊断程序，请先构建或发布。目标目录：$directory"
    }
    Write-Host "诊断使用的程序目录：$directory"
    return $directory
}
