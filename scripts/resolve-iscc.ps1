#Requires -Version 7.0
Set-StrictMode -Version Latest

function Resolve-MamboIsccPath([string]$IsccPath) {
    if (-not $IsccPath) {
        $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($compiler) { $IsccPath = $compiler.Source }
        else {
            $compilerCandidates = @((Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'), (Join-Path $env:LOCALAPPDATA 'Programs/Inno Setup 6/ISCC.exe'))
            # Inno Setup 6.7.3 installed by winget records its per-user directory in HKCU.
            foreach ($registryPath in @(
                'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
                'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
                'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1'
            )) {
                $installation = Get-ItemProperty -LiteralPath $registryPath -Name InstallLocation -ErrorAction SilentlyContinue
                if ($installation -and $installation.InstallLocation) {
                    $compilerCandidates += Join-Path $installation.InstallLocation 'ISCC.exe'
                }
            }
            foreach ($candidate in ($compilerCandidates | Select-Object -Unique)) {
                if (Test-Path -LiteralPath $candidate -PathType Leaf) { $IsccPath = $candidate; break }
            }
        }
    }
    if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) { throw '未找到或无法读取 Inno Setup 编译器，请用 -IsccPath 指定 ISCC.exe。' }
    return (Get-Item -LiteralPath $IsccPath).FullName
}
