param([switch]$Test, [switch]$LiveData, [switch]$LiveWindow)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $compiler)) {
    throw '找不到 64 位 .NET Framework C# 编译器。'
}

$output = Join-Path $root 'artifacts'
New-Item -Path $output -ItemType Directory -Force | Out-Null
$sources = @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Filter '*.cs' -File | ForEach-Object FullName)
$manifest = Join-Path $root 'src/app.manifest'
$compilerArgs = @('/nologo', '/platform:x64', '/optimize+', '/codepage:65001',
    '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll',
    "/r:$framework/WPF/UIAutomationClient.dll", "/r:$framework/WPF/UIAutomationTypes.dll",
    "/r:$framework/WPF/WindowsBase.dll",
    "/win32manifest:$manifest")
$exe = Join-Path $output 'CodexTokenHover.exe'
& $compiler @compilerArgs '/target:winexe' "/out:$exe" @sources
if ($LASTEXITCODE -ne 0) { throw '浮窗编译失败。' }
Write-Output $exe

if ($Test -or $LiveData -or $LiveWindow) {
    $testExe = Join-Path $output 'CodexTokenHover.Tests.exe'
    $testSource = Join-Path $root 'tests/Checks.cs'
    $providerArgs = @("/r:$framework/WPF/UIAutomationProvider.dll")
    & $compiler @compilerArgs @providerArgs '/target:exe' '/main:CodexUsageOverlay.Checks' "/out:$testExe" @sources $testSource
    if ($LASTEXITCODE -ne 0) { throw '测试编译失败。' }
    $testArgs = @()
    if ($LiveData) { $testArgs += '--live-data' }
    if ($LiveWindow) { $testArgs += '--live-window' }
    & $testExe @testArgs
    if ($LASTEXITCODE -ne 0) { throw '验证未通过。' }
}
