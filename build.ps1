param(
    [ValidateSet('x64', 'x86')]
    [string]$Platform = 'x64'
)

$ErrorActionPreference = 'Stop'

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) {
    throw 'Could not locate .NET Framework csc.exe compiler.'
}

$distDir = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

$out = Join-Path $distDir 'InstantDesktop.exe'

# Windows locks a running .exe, so ask a running copy of this build to close first.
$running = @(Get-Process InstantDesktop -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $out })
if ($running.Count -gt 0) {
    Start-Process -FilePath $out -ArgumentList '--quit' -Wait
    if (-not $running[0].WaitForExit(5000)) {
        throw 'InstantDesktop is still running. Exit it from the tray icon, then build again.'
    }
    Write-Output 'Closed the running copy. Start it again after the build.'
}

$sources = Get-ChildItem (Join-Path $PSScriptRoot 'src') -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }

& $csc /target:winexe /platform:$Platform /optimize+ /warn:4 /out:$out `
    "/win32manifest:$(Join-Path $PSScriptRoot 'src\app.manifest')" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    $sources

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$hash = (Get-FileHash -Path $out -Algorithm SHA256).Hash
$size = (Get-Item $out).Length
Write-Output "Built: $out ($size bytes, $Platform)"
Write-Output "SHA256: $hash"
