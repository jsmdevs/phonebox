<#
.SYNOPSIS
  Fork: instala LibreHardwareMonitor para que PhoneBox muestre la temperatura y la potencia del procesador.

.DESCRIPTION
  En Windows, PhoneBox lee la temperatura y los watts de la CPU solamente del servidor web de LibreHardwareMonitor
  (http://127.0.0.1:<puerto>/data.json). Este script lo deja listo, sin tocar nada a mano:

  1. Pide permiso de administrador (Windows muestra su aviso). Lo que sigue corre en una ventana aparte.
  2. Instala el driver PawnIO si falta (instalador oficial firmado, github.com/namazso/PawnIO.Setup). Lo usan las
     versiones actuales de LibreHardwareMonitor en lugar de WinRing0, el driver que Defender marca como amenaza.
  3. Descarga la ultima version de LibreHardwareMonitor (github.com/LibreHardwareMonitor/LibreHardwareMonitor),
     comprueba el SHA-256 que publica GitHub y la copia en %ProgramFiles%\LibreHardwareMonitor (solo un administrador
     puede cambiar esa carpeta, y el programa corre como administrador).
  4. Lo configura: servidor web prendido en el puerto que usa PhoneBox, arranca minimizado en la bandeja y cerrar la
     ventana lo deja en la bandeja. En una instalacion nueva tambien deja de leer discos y placas de red (PhoneBox ya
     los lee por su cuenta), para gastar menos.
  5. Crea la tarea "PhoneBox - LibreHardwareMonitor" que lo abre como administrador al iniciar sesion, y lo arranca.

  Correrlo otra vez actualiza LibreHardwareMonitor y repara la configuracion y la tarea.

.EXAMPLE
  .\scripts\install-cpu-sensors.ps1             # instala, actualiza o repara
  .\scripts\install-cpu-sensors.ps1 -Check      # solo dice si esta instalado y si responde
  .\scripts\install-cpu-sensors.ps1 -Uninstall  # saca la tarea y la carpeta (PawnIO queda: se quita desde Aplicaciones)
#>
param(
    [switch]$Check,      # muestra el estado; no cambia nada ni pide administrador
    [switch]$Status,     # como -Check pero solo devuelve un objeto (lo usa install.ps1)
    [switch]$Uninstall,
    [int]$Port = 0,      # puerto del servidor web; por defecto el de la configuracion de PhoneBox (8085)
    [string]$ForUser,    # internos: los pasa la copia sin elevar a la elevada
    [string]$Log,
    [switch]$Elevated
)
$ErrorActionPreference = 'Stop'
$TaskName = 'PhoneBox - LibreHardwareMonitor'
$Dir = Join-Path $env:ProgramFiles 'LibreHardwareMonitor'
$Exe = Join-Path $Dir 'LibreHardwareMonitor.exe'
$Settings = Join-Path $Dir 'LibreHardwareMonitor.config'
$UA = @{ 'User-Agent' = 'phonebox-fork-installer' }

function Get-PhoneBoxPort {
    try {
        $p = (Get-Content (Join-Path $env:APPDATA 'PhoneBox\config.json') -Raw | ConvertFrom-Json).libreHardwareMonitorPort
        if ($p -as [int] -and [int]$p -ge 1 -and [int]$p -le 65535) { return [int]$p }
    } catch {}
    8085
}

function Get-PawnIOVersion {
    $k = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO' -ErrorAction SilentlyContinue
    if ($k -and $k.DisplayVersion) { try { return [version]$k.DisplayVersion } catch {} }
    $null
}

# temperatura (Tctl/Tdie en AMD, CPU Package en Intel) y watts del paquete, solo dentro del nodo de la CPU
function Read-CpuSensors($root) {
    $found = @{ Temp = $null; Power = $null }
    $visit = {
        param($node, [bool]$inCpu)
        if ($null -eq $node) { return }
        $inCpu = $inCpu -or ("$($node.HardwareId)" -match '^/(amdcpu|intelcpu)/')
        if ($inCpu -and $node.Value -match '^\s*(-?[\d.,]+)\s*(\S+)') {
            $n = [double]::Parse(($Matches[1] -replace ',', '.'), [Globalization.CultureInfo]::InvariantCulture)
            if ($null -eq $found.Temp -and $Matches[2] -match 'C$' -and $node.Text -in 'Core (Tctl/Tdie)', 'Tctl/Tdie', 'CPU Package', 'Tdie', 'Tctl') { $found.Temp = $n }
            if ($null -eq $found.Power -and $Matches[2] -eq 'W' -and $node.Text -in 'Package', 'CPU Package') { $found.Power = $n }
        }
        foreach ($k in @($node.Children)) { & $visit $k $inCpu }
    }
    & $visit $root $false
    $found
}

function Get-SensorStatus([int]$port) {
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    $s = [pscustomobject]@{
        Installed = (Test-Path -LiteralPath $Exe) -and [bool]$task
        Exe = Test-Path -LiteralPath $Exe; Task = [bool]$task; PawnIO = Get-PawnIOVersion
        Port = $port; Responding = $false; CpuTemp = $null; CpuPower = $null
    }
    try {
        $data = Invoke-RestMethod "http://127.0.0.1:$port/data.json" -TimeoutSec 4
        $s.Responding = $true
        $r = Read-CpuSensors $data
        $s.CpuTemp = $r.Temp; $s.CpuPower = $r.Power
    } catch {}
    $s
}

function Show-Status($s) {
    $pawn = if ($s.PawnIO) { "PawnIO $($s.PawnIO)" } else { 'PawnIO no instalado' }
    Write-Host "    LibreHardwareMonitor: $(if ($s.Exe) { 'instalado' } else { 'no instalado' }); tarea al iniciar sesion: $(if ($s.Task) { 'si' } else { 'no' }); $pawn"
    if ($s.Responding) {
        $t = if ($null -ne $s.CpuTemp) { '{0:0} C' -f $s.CpuTemp } else { 'sin temperatura' }
        $w = if ($null -ne $s.CpuPower) { '{0:0} W' -f $s.CpuPower } else { 'sin potencia' }
        Write-Host "    Servidor web en el puerto $($s.Port): responde. CPU: $t, $w" -ForegroundColor Green
    } else {
        Write-Host "    Servidor web en el puerto $($s.Port): no responde" -ForegroundColor Yellow
    }
}

function Get-ReleaseAsset([string]$repo, [string]$name) {
    $rel = Invoke-RestMethod "https://api.github.com/repos/$repo/releases/latest" -Headers $UA
    $asset = @($rel.assets | Where-Object name -eq $name)[0]
    if (-not $asset) { throw "La ultima version de $repo ($($rel.tag_name)) no trae $name" }
    [pscustomobject]@{ Tag = $rel.tag_name; Url = $asset.browser_download_url; Digest = "$($asset.digest)" }
}

function Save-Asset($asset, [string]$path) {
    Write-Host "    Descargando $($asset.Url)"
    Invoke-WebRequest -UseBasicParsing -Uri $asset.Url -OutFile $path -Headers $UA
    if ($asset.Digest -match '^sha256:([0-9a-fA-F]{64})$') {
        $want = $Matches[1]
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $want) { throw "El SHA-256 de $(Split-Path $path -Leaf) no coincide con el que publica GitHub: no se instala." }
        Write-Host '    SHA-256 verificado'
    } else {
        Write-Warning 'GitHub no publica el SHA-256 de este archivo: se confia en la descarga por HTTPS.'
    }
}

function Set-Setting([xml]$doc, [string]$key, [string]$value, [bool]$onlyIfMissing = $false) {
    $node = $doc.SelectSingleNode("/configuration/appSettings/add[@key='$key']")
    if ($node) { if (-not $onlyIfMissing) { $node.SetAttribute('value', $value) }; return }
    $add = $doc.CreateElement('add'); $add.SetAttribute('key', $key); $add.SetAttribute('value', $value)
    $doc.SelectSingleNode('/configuration/appSettings').AppendChild($add) | Out-Null
}

function Wait-Responding([int]$port, [int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    do {
        $s = Get-SensorStatus $port
        if ($s.Responding -and $null -ne $s.CpuTemp) { return $s }
        Start-Sleep 2
    } while ((Get-Date) -lt $until)
    $s
}

# ------------------------------------------------------------------ solo estado
if (-not $Port) { $Port = Get-PhoneBoxPort }
if ($Status) { return (Get-SensorStatus $Port) }
if ($Check) { Show-Status (Get-SensorStatus $Port); return }

# ------------------------------------------------------------------ sin elevar: pide administrador y espera
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $Elevated) {
    $Log = Join-Path $env:LOCALAPPDATA 'PhoneBox\cpu-sensors.log'
    New-Item -ItemType Directory -Force -Path (Split-Path $Log) | Out-Null
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated', '-Port', $Port,
        '-ForUser', "`"$env:USERDOMAIN\$env:USERNAME`"", '-Log', "`"$Log`"")
    if ($Uninstall) { $argList += '-Uninstall' }
    Write-Host "==> Sensores de CPU: $(if ($Uninstall) { 'desinstalando' } else { 'instalando' }) LibreHardwareMonitor"
    if (-not $isAdmin) { Write-Host '    Windows va a pedir permiso de administrador.' }
    try { $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru }
    catch { throw 'No se dio el permiso de administrador: no se instalo nada.' }
    if ($p.ExitCode) {
        Get-Content $Log -Tail 15 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "    $_" }
        throw "Los sensores de CPU no se instalaron (codigo $($p.ExitCode)). Log: $Log"
    }
    if (-not $Uninstall) { Show-Status (Get-SensorStatus $Port) }
    Write-Host "    Log: $Log"
    return
}

# ------------------------------------------------------------------ elevado
if (-not $isAdmin) { throw 'Esta parte necesita permiso de administrador.' }
if ($Log) { Start-Transcript -LiteralPath $Log -Force | Out-Null }
$code = 0
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('phonebox-lhm-' + [guid]::NewGuid().ToString('N'))
try {
    if (-not $ForUser) { $ForUser = "$env:USERDOMAIN\$env:USERNAME" }
    Write-Host "Puerto $Port, tarea para $ForUser"

    Write-Host '==> Cerrando LibreHardwareMonitor si estaba abierto'
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    Get-Process LibreHardwareMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep 1

    if ($Uninstall) {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $Dir) { Remove-Item -LiteralPath $Dir -Recurse -Force }
        Write-Host 'Listo: se saco la tarea y la carpeta. PawnIO queda instalado (se quita desde Configuracion > Aplicaciones).'
        return
    }
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null

    # 1. PawnIO
    $pawn = Get-PawnIOVersion
    if ($pawn -and $pawn -ge [version]'2.0') { Write-Host "==> PawnIO $pawn ya esta instalado" }
    else {
        Write-Host '==> Instalando el driver PawnIO'
        $a = Get-ReleaseAsset 'namazso/PawnIO.Setup' 'PawnIO_setup.exe'
        $setup = Join-Path $tmp 'PawnIO_setup.exe'
        Save-Asset $a $setup
        $sig = Get-AuthenticodeSignature -LiteralPath $setup
        if ($sig.Status -ne 'Valid') { throw "La firma de PawnIO_setup.exe no es valida ($($sig.Status)): no se instala." }
        Write-Host "    Firmado por: $($sig.SignerCertificate.Subject)"
        $p = Start-Process -FilePath $setup -ArgumentList '-install', '-silent' -Wait -PassThru
        $pawn = Get-PawnIOVersion
        if (-not $pawn) { throw "PawnIO no quedo instalado (codigo $($p.ExitCode))." }
        Write-Host "    PawnIO $pawn instalado"
    }

    # 2. LibreHardwareMonitor (.NET Framework: viene con Windows, no hace falta otro runtime)
    Write-Host '==> Descargando LibreHardwareMonitor'
    $a = Get-ReleaseAsset 'LibreHardwareMonitor/LibreHardwareMonitor' 'LibreHardwareMonitor.zip'
    $zip = Join-Path $tmp 'LibreHardwareMonitor.zip'
    Save-Asset $a $zip
    $unz = Join-Path $tmp 'x'
    Expand-Archive -LiteralPath $zip -DestinationPath $unz -Force
    $found = Get-ChildItem -LiteralPath $unz -Recurse -Filter 'LibreHardwareMonitor.exe' | Select-Object -First 1
    if (-not $found) { throw 'El zip no trae LibreHardwareMonitor.exe' }
    Write-Host "==> Copiando la version $($a.Tag) a $Dir"
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    Get-ChildItem -LiteralPath $found.DirectoryName -Force | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $Dir -Recurse -Force }
    Get-ChildItem -LiteralPath $Dir -Recurse -File | Unblock-File

    # 3. configuracion
    Write-Host '==> Configurando (servidor web, bandeja)'
    $fresh = -not (Test-Path -LiteralPath $Settings)
    [xml]$doc = if ($fresh) { '<?xml version="1.0" encoding="utf-8"?><configuration><appSettings /></configuration>' } else { Get-Content -LiteralPath $Settings -Raw }
    if (-not $doc.SelectSingleNode('/configuration/appSettings')) { $doc.DocumentElement.AppendChild($doc.CreateElement('appSettings')) | Out-Null }
    Set-Setting $doc 'runWebServerMenuItem' 'true'
    Set-Setting $doc 'listenerPort' "$Port"
    Set-Setting $doc 'authenticationEnabled' 'false'
    Set-Setting $doc 'startMinMenuItem' 'true'
    Set-Setting $doc 'minTrayMenuItem' 'true'
    Set-Setting $doc 'minCloseMenuItem' 'true'
    Set-Setting $doc 'hddMenuItem' 'false' $true
    Set-Setting $doc 'nicMenuItem' 'false' $true
    $doc.Save($Settings)

    # 4. tarea al iniciar sesion, como administrador
    Write-Host "==> Tarea '$TaskName' (al iniciar sesion, como administrador)"
    $action = New-ScheduledTaskAction -Execute $Exe -WorkingDirectory $Dir
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $ForUser
    $principal = New-ScheduledTaskPrincipal -UserId $ForUser -LogonType Interactive -RunLevel Highest
    $set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
        -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -Priority 4 # normal priority, not below normal
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $set `
        -Description 'PhoneBox (fork): abre LibreHardwareMonitor para la temperatura y la potencia de la CPU.' -Force | Out-Null

    Write-Host '==> Arrancando LibreHardwareMonitor'
    Start-ScheduledTask -TaskName $TaskName
    $s = Wait-Responding $Port 45
    Show-Status $s
    if (-not $s.Responding) { Write-Warning 'Todavia no responde. Si sigue asi, abrilo desde la bandeja y fijate en Options > Remote Web Server.' }
} catch {
    $code = 1
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
} finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    if ($Log) { Stop-Transcript | Out-Null }
}
exit $code
