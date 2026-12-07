#requires -Version 5.1
# Android battery graph checks: ADB output fixtures, collector scenarios with fake USB, ADB and WPD
# sources, graph sizing and drawing, and settings. Nothing here touches real devices or the user's
# configuration. Run with Windows PowerShell 5.1 (powershell.exe).
param([Parameter(Mandatory)] [string]$Dll)
$ErrorActionPreference = 'Stop'
$WarningPreference = 'Stop'

$dllPath = (Resolve-Path -LiteralPath $Dll).Path
$binDirectory = Split-Path -Parent $dllPath
$json = Join-Path $binDirectory 'Newtonsoft.Json.dll'
$null = [Reflection.Assembly]::LoadFrom($dllPath)
$null = [Reflection.Assembly]::LoadFrom($json)

$source = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'AndroidTests.cs') -Raw -Encoding UTF8
Add-Type -TypeDefinition $source -Language CSharp -ReferencedAssemblies @(
    'System.Core', 'System.Drawing', 'System.Windows.Forms', $dllPath, $json)

$failures = 0
$results = [AndroidTests.Runner]::Run((Join-Path $PSScriptRoot 'fixtures'), [ref]$failures)
$results
if ($failures -gt 0) {
    throw "$failures Android check(s) failed."
}
"All $($results.Count) Android checks passed."
