# Builds and runs the automated tests for the shortcut rules.
# They use a pretend keyboard, so it is safe to run them while you work.
$ErrorActionPreference = 'Stop'

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
}

$distDir = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$out = Join-Path $distDir 'InstantDesktop.Tests.exe'

# Only the files that never touch the real keyboard hook or tray icon.
$sources = @(
    'src\ShortcutLogic.cs'
    'src\DesktopNavigator.cs'
    'src\AsyncLogger.cs'
    'src\Config.cs'
    'src\NativeMethods.cs'
    'tests\ShortcutLogicTests.cs'
) | ForEach-Object { Join-Path $PSScriptRoot $_ }

& $csc /nologo /target:exe /platform:anycpu /optimize+ /warn:4 /out:$out $sources
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $out
exit $LASTEXITCODE
