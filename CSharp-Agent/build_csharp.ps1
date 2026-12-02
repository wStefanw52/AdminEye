param(
    [string]$IconPath = (Join-Path $PSScriptRoot 'AdminEye.ico'),
    [string]$DisplayName = 'AdminEye'
)

$ErrorActionPreference = 'Stop'
$DisplayName = $DisplayName.Trim()
if ([string]::IsNullOrWhiteSpace($DisplayName)) { throw 'Enter a name.' }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$iconOption = @()
if ($IconPath) {
    $icon = Get-Item -LiteralPath $IconPath
    if ($icon.PSIsContainer -or $icon.Extension -ne '.ico') { throw 'Choose a Windows .ico file.' }
    $iconOption = @('/win32icon:' + $icon.FullName)
}
$sourceFiles = 'NodeWatchLauncher.cs','NodeWatchAgentNative.cs','NodeWatchAgentWindows.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
$output = Join-Path $PSScriptRoot 'AdminEye.exe'
if (Test-Path -LiteralPath $output) {
    try { [IO.File]::Open($output,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None).Dispose() }
    catch [IO.IOException] { throw 'AdminEye.exe is busy. Stop the agent, close its window, and build again.' }
}
$metadata = Join-Path ([IO.Path]::GetTempPath()) ('AdminEye-' + [guid]::NewGuid().ToString('N') + '.cs')
try {
    $title = $DisplayName.Replace('"', '""')
    [IO.File]::WriteAllLines($metadata, @('[assembly: System.Reflection.AssemblyTitle(@"' + $title + '")]', '[assembly: System.Reflection.AssemblyProduct(@"' + $title + '")]'), [Text.Encoding]::UTF8)
    & $compiler /nologo /codepage:65001 /platform:x64 /target:winexe /optimize+ ('/out:'+$output) @iconOption /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Security.dll /reference:System.Web.Extensions.dll $sourceFiles $metadata
    if ($LASTEXITCODE -ne 0) { throw 'AdminEye C# build failed.' }
} finally { if (Test-Path -LiteralPath $metadata) { Remove-Item -LiteralPath $metadata } }
Get-Item -LiteralPath $output
