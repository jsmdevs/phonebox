<#
.SYNOPSIS
  Installs (or updates) PhoneBox on this computer and, optionally, on the connected phone.

.DESCRIPTION
  1. Publishes the agent to a temporary staging folder.
  2. Stops a running agent and installs the staged build in %LOCALAPPDATA%\PhoneBox\app.
  3. Optionally starts the agent with Windows (fork: a logon task, "PhoneBox - agente", instead of a Startup shortcut).
  4. Optionally installs the panel APK on the connected phone: the newest of dist\ and the last build, rebuilt
     first when the app's sources are newer (or with -BuildApk).
  5. Starts the agent (it lives in the system tray).
  6. Fork: CPU temperature and power. With -CpuSensors it installs (or repairs) LibreHardwareMonitor through
     scripts\install-cpu-sensors.ps1; run by hand without it, it asks once. Called from another script (the daily
     fork update) or non-interactively it never asks: it only reports whether the sensors answer.

.EXAMPLE
  .\scripts\install.ps1                 # agent only
  .\scripts\install.ps1 -Apk -Autostart # agent + phone app + start with Windows
  .\scripts\install.ps1 -CpuSensors     # fork: also CPU temperature/power (LibreHardwareMonitor, asks for admin)
#>
param(
    [switch]$Apk,        # also install the Android panel on the connected phone
    [switch]$BuildApk,   # with -Apk: always build the APK first
    [switch]$Autostart,  # start the agent with Windows
    [string]$Serial,     # phone serial when several devices are connected
    [switch]$CpuSensors, # fork: install or repair LibreHardwareMonitor for CPU temperature/power, without asking
    [switch]$NoCpuSensors # fork: skip the CPU sensors step
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
. (Join-Path $PSScriptRoot 'install-apk.ps1')
$app = Join-Path $env:LOCALAPPDATA 'PhoneBox\app'
$exe = Join-Path $app 'PhoneBoxAgent.exe'
$AgentTaskName = 'PhoneBox - agente' # fork: start with Windows (-Autostart)

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET 10 SDK is required: winget install Microsoft.DotNet.SDK.10' }
$stage = Join-Path ([IO.Path]::GetTempPath()) ('phonebox-publish-' + [guid]::NewGuid().ToString('N'))
try {
    Write-Host '==> Publishing agent'
    dotnet publish (Join-Path $root 'agent\PhoneBox.Agent') -c Release -f net10.0-windows10.0.19041.0 -o $stage --nologo -v q --disable-build-servers
    if ($LASTEXITCODE) { throw "dotnet publish failed (exit code $LASTEXITCODE); the installed agent was not updated" }
    if (-not (Test-Path -LiteralPath (Join-Path $stage 'PhoneBoxAgent.exe') -PathType Leaf)) {
        throw 'publish failed: staged agent executable not found'
    }

    Write-Host '==> Stopping running agent'
    Get-Process PhoneBoxAgent, DeskAgent -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500

    Write-Host "==> Installing to $app"
    New-Item -ItemType Directory -Path $app -Force | Out-Null
    foreach ($entry in (Get-ChildItem -LiteralPath $stage -Force)) {
        Copy-Item -LiteralPath $entry.FullName -Destination $app -Recurse -Force
    }
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
}

# Leftover shortcut from the pre-PhoneBox "DeskAgent" prototype.
$startup = [Environment]::GetFolderPath('Startup')
Remove-Item (Join-Path $startup 'DeskAgent.lnk') -ErrorAction SilentlyContinue

$programs = [Environment]::GetFolderPath('Programs')
if ($programs -and (Test-Path $programs)) {
    Write-Host '==> Adding Start Menu shortcut'
    # a shortcut that cannot be written must not stop the script before the agent is started again
    try {
        $shell = New-Object -ComObject WScript.Shell
        $lnk = $shell.CreateShortcut((Join-Path $programs 'PhoneBox.lnk'))
        $lnk.TargetPath = $exe
        $lnk.WorkingDirectory = $app
        $lnk.Description = 'PhoneBox agent'
        $lnk.Save()
    } catch {
        Write-Warning "Could not create the Start Menu shortcut: $($_.Exception.Message)"
    }
}

if ($Autostart) {
    # Fork: a logon task instead of the Startup folder, which Windows runs late (after Explorer and a startup delay).
    # It starts a few seconds after the "PhoneBox - LibreHardwareMonitor" task (no delay), so the CPU temperature is
    # there from the start; the agent also keeps retrying LibreHardwareMonitor every 2 s for its first minutes.
    # A normal-rights task for this user: no administrator needed.
    Write-Host "==> Start with Windows: task '$AgentTaskName' at logon"
    try {
        $me = "$env:USERDOMAIN\$env:USERNAME"
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $me
        $trigger.Delay = 'PT5S'
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
            -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -Priority 4
        Register-ScheduledTask -TaskName $AgentTaskName -Force `
            -Action (New-ScheduledTaskAction -Execute $exe -WorkingDirectory $app) -Trigger $trigger -Settings $settings `
            -Principal (New-ScheduledTaskPrincipal -UserId $me -LogonType Interactive -RunLevel Limited) `
            -Description 'PhoneBox (fork): starts the PhoneBox agent at logon.' | Out-Null
        Remove-Item (Join-Path $startup 'PhoneBox.lnk') -ErrorAction SilentlyContinue
    } catch {
        Write-Warning "Could not register the logon task ($($_.Exception.Message)); using a Startup shortcut instead"
        $shell = New-Object -ComObject WScript.Shell
        $lnk = $shell.CreateShortcut((Join-Path $startup 'PhoneBox.lnk'))
        $lnk.TargetPath = $exe
        $lnk.WorkingDirectory = $app
        $lnk.Description = 'PhoneBox agent'
        $lnk.Save()
    }
}

# Its port: the one saved in its settings (#682), 8765 unless changed under Settings > System > Local port.
$settingsUrl = 'http://127.0.0.1:8765'
$portFile = Join-Path ([IO.Path]::GetTempPath()) ('phonebox-port-' + [guid]::NewGuid().ToString('N'))
try {
    # the pipe makes PowerShell wait for the agent (a Windows program) to exit; stderr lines are not errors here
    & { $ErrorActionPreference = 'Continue'; & $exe --print-install-dir --write-port $portFile 2>&1 | Out-Null }
    $saved = @(Get-Content -LiteralPath $portFile -ErrorAction Stop) -match '^saved=\d+$'
    if ($saved) { $settingsUrl = 'http://127.0.0.1:' + ($saved[0] -replace '^saved=') }
} catch {
    Write-Warning "Could not read the agent's saved port, so 8765 is assumed: $($_.Exception.Message)"
} finally { Remove-Item -LiteralPath $portFile -ErrorAction SilentlyContinue }

Write-Host '==> Starting agent'
# A failed start must not skip the phone app below, but it is still a failure: it is raised once that step ran.
# A slow answer from a started agent is only a warning.
$launchError = $null
try { Start-Process $exe -WorkingDirectory $app } catch { $launchError = $_ }
if (-not $launchError) {
    # the first start of a new build can take several seconds; as many tries as setup.ps1
    $up = $false
    for ($i = 0; $i -lt 30 -and -not $up; $i++) {
        Start-Sleep -Milliseconds 700
        try { Invoke-RestMethod "$settingsUrl/api/info" -TimeoutSec 2 | Out-Null; $up = $true } catch { }
    }
    if ($up) { Write-Host "PhoneBox is running. Settings: $settingsUrl  (or the tray icon)" }
    else { Write-Warning "The agent did not respond; see $env:LOCALAPPDATA\PhoneBox\agent.log" }
}

# Fork: CPU temperature and power come from LibreHardwareMonitor on Windows. A failure here never stops the install.
$cpuSensorScript = Join-Path $PSScriptRoot 'install-cpu-sensors.ps1'
if (-not $NoCpuSensors -and (Test-Path -LiteralPath $cpuSensorScript)) {
    try {
        $declined = Join-Path $env:LOCALAPPDATA 'PhoneBox\cpu-sensors-declined'
        # asked only when a person ran this script directly: never from the hidden daily update task or another script
        $byHand = [Environment]::UserInteractive -and -not [Console]::IsInputRedirected -and
            -not ([Environment]::GetCommandLineArgs() -match '^-(NonI|WindowStyle$|w$)') -and
            -not @(Get-PSCallStack | Select-Object -Skip 1 | Where-Object { $_.ScriptName -and $_.ScriptName -ne $PSCommandPath }).Count
        $sensorState = & $cpuSensorScript -Status
        if ($CpuSensors) { & $cpuSensorScript }
        elseif ($sensorState.Installed) {
            if ($sensorState.Responding) { Write-Host '==> CPU sensors: LibreHardwareMonitor is answering' }
            else { Write-Warning 'CPU sensors: LibreHardwareMonitor is installed but not answering. Repair: .\scripts\install.ps1 -CpuSensors' }
        } elseif ($byHand -and -not (Test-Path -LiteralPath $declined)) {
            Write-Host ''
            Write-Host 'Sensores de CPU: PhoneBox puede mostrar la temperatura y los watts del procesador si instala'
            Write-Host 'LibreHardwareMonitor y su driver PawnIO (pide permiso de administrador, arranca solo al iniciar sesion).'
            $answer = Read-Host 'Instalarlos ahora? [s/N]'
            if ($answer -match '^\s*(s|si|y|yes)\s*$') { & $cpuSensorScript }
            else {
                New-Item -ItemType File -Force -Path $declined | Out-Null
                Write-Host 'No se instalan (no se vuelve a preguntar). Para hacerlo despues: .\scripts\install.ps1 -CpuSensors'
            }
        }
    } catch {
        Write-Warning "CPU sensors: $($_.Exception.Message)"
    }
}

if ($Apk) {
    $adb = (Get-Command adb -ErrorAction SilentlyContinue).Source
    if (-not $adb) {
        $adb = @("$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe") +
            (Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Directory -Filter 'Google.PlatformTools*' -ErrorAction SilentlyContinue |
                ForEach-Object { Join-Path $_.FullName 'platform-tools\adb.exe' }) |
            Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if (-not $adb) { throw 'adb not found: winget install Google.PlatformTools' }

    $built = Join-Path $root 'android\app\build\outputs\apk\github\release\app-github-release.apk'
    $apkFile = @(Get-ChildItem (Join-Path $root 'dist') -Filter 'PhoneBox-*.apk' -ErrorAction SilentlyContinue) +
        @(Get-Item $built -ErrorAction SilentlyContinue) | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (Test-Path (Join-Path $root 'android\gradlew.bat')) {
        # in a source checkout, an APK from an older release must not win over newer app sources
        $newestSource = Get-ChildItem (Join-Path $root 'android\app\src') -Recurse -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($BuildApk -or -not $apkFile -or $newestSource.LastWriteTime -gt $apkFile.LastWriteTime) {
            Write-Host '==> Building the APK'
            Push-Location (Join-Path $root 'android')
            try { .\gradlew.bat assembleGithubRelease --console=plain -q; if ($LASTEXITCODE) { throw "the Android build failed (exit code $LASTEXITCODE); the phone app was not updated" } } finally { Pop-Location }
            $apkFile = Get-Item $built
        }
    }
    if (-not $apkFile) { throw 'No APK found in dist\ and no Android sources to build one' }
    if (-not $Serial) {
        $devices = @(& $adb devices | Select-Object -Skip 1 | Where-Object { $_ -match "`tdevice$" } | ForEach-Object { ($_ -split "`t")[0] })
        if ($devices.Count -eq 0) { throw 'No authorised Android device found (check the USB debugging prompt on the phone).' }
        if ($devices.Count -gt 1) { throw "Several devices are connected; pick one with -Serial: $($devices -join ', ')" }
        $Serial = $devices[0]
    }
    Write-Host "==> Installing $($apkFile.Name) on $Serial"
    $target = @('-s', $Serial)
    $out = Install-PhoneBoxApk -Adb $adb -ApkPath $apkFile.FullName -Serial $Serial
    $out | Select-Object -Last 1
    & $adb @target shell am start -n net.oxog.phonebox.deskpanel/.MainActivity | Out-Null
}

# the agent could not be started (see above): the phone step ran, the install still failed
if ($launchError) { throw $launchError }
