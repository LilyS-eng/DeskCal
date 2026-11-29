$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$app = New-Object Windows.Application
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path 'Windows/bin/Release/net48/DeskCal.WpfDiagnostic.exe'))
$type = $assembly.GetType('DeskCal.Widget', $true)
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$window = [Activator]::CreateInstance($type)
try {
    $window.Show()
    $deadline = (Get-Date).AddSeconds(15)
    while ($type.GetField('needsReveal',$flags).GetValue($window)) {
        if ((Get-Date) -gt $deadline) { throw 'Cold reveal timed out' }
        $window.Dispatcher.Invoke([Action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
    }
    $menu = $type.GetField('menu',$flags).GetValue($window)
    $items = @($menu.Items | Where-Object { $_.HasDropDownItems } | ForEach-Object { $_.DropDownItems })
    foreach ($label in 'C1','C2') {
        $item = @($items | Where-Object { $_.Text -like "$label *" })
        if ($item.Count -ne 1) { throw "Missing $label option" }
        $item[0].PerformClick()
        $type.GetMethod('ToggleVisibility',$flags).Invoke($window,@())
    }
    $hold = @($menu.Items | Where-Object { $_.Text -like 'L *' })
    if ($hold.Count -ne 1) { throw 'Missing L fallback' }
    $hold[0].PerformClick()
    $window.Dispatcher.Invoke([Action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
} finally {
    $type.GetMethod('Exit',$flags).Invoke($window,@())
}
$log = Get-Content -Raw (Get-ChildItem "$env:LOCALAPPDATA/DeskCal/logs/*-$PID.log" | Select-Object -Last 1).FullName
if ($log -notmatch 'pixel probe 1 L end held') { throw 'Menu did not run L' }
foreach ($entry in @('1 C','2 CNoFlush')) {
    $trial = [regex]::Match($log,"(?s)TRIAL $entry begin.*?TRIAL $entry end").Value
    $writes = [regex]::Matches($trial,'DwmSet attr=13 requested=(\d) hr=00000000')
    if ($writes.Count -ne 2 -or $writes[0].Groups[1].Value -ne '1' -or $writes[1].Groups[1].Value -ne '0') { throw "Incorrect cloak writes: $entry" }
    $between = $trial.Substring($writes[0].Index,$writes[1].Index-$writes[0].Index)
    $expected = [int]($entry -eq '1 C')
    if ([regex]::Matches($trial,'DwmFlush hr=').Count -ne $expected -or [regex]::Matches($between,'DwmFlush hr=00000000').Count -ne $expected) { throw "Incorrect flush: $entry" }
    if ($trial -match 'IsVisibleChanged|before Hide|before Show|WM_SIZE |snapshotError') { throw "Unexpected window transition: $entry" }
}
