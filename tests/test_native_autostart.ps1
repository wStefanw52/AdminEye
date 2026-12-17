$ErrorActionPreference = 'Stop'
$exe = Join-Path (Split-Path $PSScriptRoot) 'CSharp-Agent\AdminEye.exe'
$assembly = [Reflection.Assembly]::LoadFile($exe)
$method = $assembly.GetType('NodeWatchLauncher').GetMethod('UpdateAutoStartKey', [Reflection.BindingFlags]'NonPublic,Static')
$testPath = 'Software\NodeWatch\Tests\' + [Guid]::NewGuid().ToString('N')
$run = $null
$owner = $null
try {
    $run = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($testPath + '\Run')
    $owner = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($testPath + '\Owner')
    $legacy = 'NodeWatch_test'
    $command = '"C:\Test\agent.exe" --auto'
    $run.SetValue($legacy, $command)
    $run.SetValue('Unrelated', 'other.exe')
    $method.Invoke($null, @($run, $owner, $true, 'First name', $command, $legacy))
    if ($run.GetValue('First name') -ne $command -or $null -ne $run.GetValue($legacy)) { throw 'Legacy migration failed.' }
    $renamedCommand = '"C:\Test\renamed.exe" --auto'
    $method.Invoke($null, @($run, $owner, $true, 'Second name', $renamedCommand, $legacy))
    if ($null -ne $run.GetValue('First name') -or $run.GetValue('Second name') -ne $renamedCommand) { throw 'Rename migration failed.' }
    $run.SetValue('Occupied', 'unrelated.exe')
    $method.Invoke($null, @($run, $owner, $true, 'Occupied', $renamedCommand, $legacy))
    if ($run.GetValue('Occupied') -ne 'unrelated.exe' -or $run.GetValue('Occupied (' + $legacy + ')') -ne $renamedCommand) { throw 'Collision handling failed.' }
    $method.Invoke($null, @($run, $owner, $false, 'New name after rebuild', $renamedCommand, $legacy))
    if ($run.ValueCount -ne 2 -or $run.GetValue('Unrelated') -ne 'other.exe' -or $run.GetValue('Occupied') -ne 'unrelated.exe' -or $owner.ValueCount -ne 0) { throw 'Disable removed unrelated entries or left stale entries.' }
    'Native autostart tests passed (isolated registry keys).'
} finally {
    if ($run) { $run.Dispose() }
    if ($owner) { $owner.Dispose() }
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($testPath, $false)
}
