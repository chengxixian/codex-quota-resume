# Rebuild CodexQuotaResume.exe with the .NET Framework 4.x compiler that ships with Windows.
# Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
param([switch]$NoIcon)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$runtime = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $runtime 'csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw "找不到 C# 编译器：$csc"
}

$source = Join-Path $here 'CodexQuotaResume.cs'
$manifest = Join-Path $here 'app.manifest'
$icon = Join-Path $here 'app.ico'
$makeIcon = Join-Path $here 'make-icon.ps1'
$output = Join-Path $here 'CodexQuotaResume.exe'

if (-not $NoIcon -and -not (Test-Path -LiteralPath $icon)) {
    & $makeIcon
}

$compilerArgs = @(
    '/nologo',
    '/target:winexe',
    '/optimize+',
    '/platform:anycpu',
    '/codepage:65001',
    '/utf8output',
    "/out:$output",
    "/win32manifest:$manifest"
)
if (-not $NoIcon -and (Test-Path -LiteralPath $icon)) {
    $compilerArgs += "/win32icon:$icon"
}
foreach ($name in @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Web.Extensions.dll')) {
    $reference = Join-Path $runtime $name
    if (-not (Test-Path -LiteralPath $reference)) { throw "缺少引用程序集：$reference" }
    $compilerArgs += "/reference:$reference"
}
$compilerArgs += $source

& $csc @compilerArgs
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码 $LASTEXITCODE"
}

$item = Get-Item -LiteralPath $output
$hash = Get-FileHash -LiteralPath $output -Algorithm SHA256
Write-Output "built: $($item.FullName)"
Write-Output "size: $($item.Length) bytes"
Write-Output "sha256: $($hash.Hash)"
