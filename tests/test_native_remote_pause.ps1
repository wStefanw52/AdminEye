$ErrorActionPreference = 'Stop'
$exe = Join-Path (Split-Path $PSScriptRoot) 'CSharp-Agent\AdminEye.exe'
$assembly = [Reflection.Assembly]::LoadFile($exe)
$native = $assembly.GetType('NodeWatchAgentNative')
$flags = [Reflection.BindingFlags]'NonPublic,Static'
$pause = $native.GetMethod('PauseMonitoring', $flags)
$resume = $native.GetMethod('ResumeMonitoring', $flags)
$paused = $native.GetField('Paused', $flags)
$oldPaused = $paused.GetValue($null)
$script:pauseCalls = 0
try {
    $paused.SetValue($null, $false)
    $disable = [Action]{
        if (-not $paused.GetValue($null)) { throw 'Pause must precede autostart changes.' }
        $script:pauseCalls++
    }
    $pause.Invoke($null, [object[]]@($disable))
    if (-not $paused.GetValue($null) -or $script:pauseCalls -ne 1) { throw 'Remote pause did not disable autostart.' }
    $paused.SetValue($null, $false)
    $failure = [Action]{ throw [UnauthorizedAccessException]::new('Test failure') }
    $pause.Invoke($null, [object[]]@($failure))
    if (-not $paused.GetValue($null)) { throw 'Autostart failure prevented monitoring pause.' }
    $script:resumeCalls = 0
    $enable = [Action]{ $script:resumeCalls++ }
    $resume.Invoke($null, [object[]]@($enable))
    if ($paused.GetValue($null) -or $script:resumeCalls -ne 1) { throw 'Resume did not enable autostart.' }
    $paused.SetValue($null, $true)
    $resume.Invoke($null, [object[]]@($failure))
    if ($paused.GetValue($null)) { throw 'Autostart failure prevented resume.' }
    'Native remote pause tests passed (no working registry or settings changes).'
} finally {
    $paused.SetValue($null, $oldPaused)
}
