# Installs, updates and uninstalls FrameLift for real and checks each step. Meant for a throwaway machine (GitHub Actions).
$ErrorActionPreference = "Stop"
if (-not $env:CI) { throw "This installs and removes FrameLift on this PC. It only runs on a build server (CI)." }

$setup = (Get-ChildItem "$PSScriptRoot\..\dist\FrameLift-Setup-*.exe" | Select-Object -First 1).FullName
$dir = "$env:ProgramFiles\FrameLift"
$exe = "$dir\FrameLift.exe"
$link = "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\FrameLift.lnk"
$log = "$env:RUNNER_TEMP\setup.log"

function Test-That($what, $ok) { if ($ok) { "ok    $what" } else { if (Test-Path $log) { Get-Content $log -Tail 40 }; throw "FAILED $what" } }
function Get-Main { Get-CimInstance Win32_Process -Filter "Name='FrameLift.exe'" | Where-Object { $_.CommandLine -notmatch '--watchdog' } }
function Wait-Until($seconds, $test) { for ($i = 0; $i -lt $seconds * 2; $i++) { if (& $test) { return $true }; Start-Sleep -Milliseconds 500 }; return $false }
function Invoke-Setup($file, $options) {
    $p = Start-Process $file -ArgumentList ($options + "/LOG=`"$log`"") -PassThru
    if (-not $p.WaitForExit(120000)) { $p.Kill(); Get-Content $log -Tail 40; throw "Setup did not finish: $options" }
    $p.ExitCode
}

"--- install"
Test-That "setup succeeds" ((Invoke-Setup $setup @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART")) -eq 0)
Test-That "exe is in Program Files" (Test-Path $exe)
Test-That "Start menu shortcut" (Test-Path $link)
$task = Get-ScheduledTask FrameLift -ErrorAction SilentlyContinue
Test-That "sign-in task starts the installed exe in the tray" ($task.Actions.Execute -eq $exe -and $task.Actions.Arguments -eq "--tray")
Test-That "sign-in task runs elevated, also on battery" ($task.Principal.RunLevel -eq "Highest" -and -not $task.Settings.DisallowStartIfOnBatteries)
Test-That "a silent install does not open the app" (-not (Get-Main))

"--- update while running, the way the app does it"
& $exe
Test-That "app starts and keeps running" ((Wait-Until 20 { Get-Main }) -and -not (Start-Sleep 5) -and (Get-Main))
$old = (Get-Main).ProcessId
Unregister-ScheduledTask FrameLift -Confirm:$false      # as if the user had switched autostart off
$update = Start-Process $setup -ArgumentList "/SILENT", "/NORESTART", "/UPDATE", "/LOG=`"$log`"" -PassThru
Start-Sleep 3
Test-That "setup waits for the app" (-not $update.HasExited)
Start-Process $exe "--quit" -Wait
Test-That "setup finishes" ($update.WaitForExit(120000) -and $update.ExitCode -eq 0)
Test-That "the new copy opens by itself" (Wait-Until 20 { $m = Get-Main; $m -and $m.ProcessId -ne $old })
Test-That "autostart stays off after an update" (-not (Get-ScheduledTask FrameLift -ErrorAction SilentlyContinue))

"--- install over a running copy"
Start-Sleep 5
Test-That "setup closes the app by itself" ((Invoke-Setup $setup @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART")) -eq 0)

"--- uninstall while running"
& $exe
Test-That "app starts" (Wait-Until 20 { Get-Main })
Start-Sleep 5
Test-That "uninstall succeeds" ((Invoke-Setup "$dir\unins000.exe" @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART")) -eq 0)
Test-That "files are gone" (Wait-Until 20 { -not (Test-Path $exe) })
Test-That "nothing is left running" (-not (Get-CimInstance Win32_Process -Filter "Name='FrameLift.exe'"))
Test-That "shortcut is gone" (-not (Test-Path $link))
Test-That "sign-in task is gone" (-not (Get-ScheduledTask FrameLift -ErrorAction SilentlyContinue))
"All installer checks passed."
