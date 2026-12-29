<#
.SYNOPSIS
  Actualiza solo el fork de PhoneBox (jsmdevs/phonebox) cuando ersinkoc/phonebox publica una version nueva.

.DESCRIPTION
  Pensado para correr una vez por dia desde una Tarea Programada de Windows (ver -Register).

  1. git fetch de upstream (con tags). Si la ultima version vX.Y.Z de upstream ya esta debajo de la rama de
     parches ($StackBranch), termina sin tocar nada.
  2. Si hay version nueva: busca el telefono por ADB (USB o Wi-Fi; si esta por Wi-Fi y no conectado, lo reconecta
     por mDNS como el agente), hace backup (ramas backup/<fecha>-*
     y carpeta %USERPROFILE%\phonebox-backups\<fecha>-autoupdate-<version> con config, agente instalado, APK
     del telefono y debug.keystore).
  3. En una copia aparte (git worktree, el checkout normal no se toca) rebasea los parches sobre la version
     nueva, corre los tests del agente y compila agente + APK.
  4. Instala con scripts\install.ps1 -Apk -Autostart y verifica las versiones en la PC y en el telefono.
  5. Mueve la rama $StackBranch y main locales, y sube al fork: main (= upstream), tags v*, y la rama de
     parches con --force-with-lease (el rebase reescribe la historia).
  Si algo falla antes de instalar: nada cambia. Si falla la instalacion: vuelve a poner el agente anterior.
  En todos los casos: log en %LOCALAPPDATA%\PhoneBox\autoupdate\logs y notificacion de Windows si hubo algo.

.EXAMPLE
  .\fork-autoupdate.ps1 -Check      # solo dice si hay version nueva; no cambia nada
  .\fork-autoupdate.ps1 -Rehearse   # ensayo: rebase + tests + build en una copia aparte; no instala ni sube nada
  .\fork-autoupdate.ps1             # actualizacion completa (lo que corre la tarea)
  .\fork-autoupdate.ps1 -Register -At 14:00   # copia el script y registra la tarea diaria
#>
param(
    [switch]$Check,
    [switch]$Rehearse,
    [switch]$NoPush,
    [switch]$Register,
    [string]$At = '14:00',
    [string]$RepoDir = 'C:\Users\joaqu\phonebox',
    [string]$StackBranch = 'blackout',
    [string]$Serial = '',   # vacio = el "Telefono a usar" del agente, o el telefono conectado (USB o Wi-Fi) que tenga PhoneBox
    [string]$BackupRoot = (Join-Path $env:USERPROFILE 'phonebox-backups'),
    [switch]$Quiet      # sin notificacion de Windows (para pruebas a mano)
)
$ErrorActionPreference = 'Stop'
$TaskName = 'PhoneBox - actualizar fork'
$WorkRoot = Join-Path $env:LOCALAPPDATA 'PhoneBox\autoupdate'
$LogDir = Join-Path $WorkRoot 'logs'
$StateFile = Join-Path $WorkRoot 'state.json'
$Package = 'net.oxog.phonebox.deskpanel'
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$LogFile = Join-Path $LogDir "$stamp.log"
# el boton "Actualizar" de Configuracion deja este archivo antes de lanzar la tarea: avisa tambien si no hay nada nuevo
$ManualFlag = Join-Path $WorkRoot 'manual-request'
$Manual = $false
if (-not $Register -and (Test-Path $ManualFlag)) { $Manual = $true; Remove-Item $ManualFlag -Force -ErrorAction SilentlyContinue }

# ------------------------------------------------------------------ registro de la tarea
if ($Register) {
    $dest = Join-Path $WorkRoot 'fork-autoupdate.ps1'
    if ($PSCommandPath -ne $dest) { Copy-Item -LiteralPath $PSCommandPath -Destination $dest -Force }
    $arg = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$dest`""
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arg -WorkingDirectory $WorkRoot
    # todos los dias a la hora $At y cada vez que inicias sesion (3 minutos despues, para que haya red y ADB)
    $logon = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
    $logon.Delay = 'PT3M'
    $trigger = @((New-ScheduledTaskTrigger -Daily -At $At), $logon)
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit (New-TimeSpan -Hours 2) -MultipleInstances IgnoreNew
    $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
        -Description 'Rebasea los parches propios de PhoneBox sobre cada version nueva de ersinkoc/phonebox, compila, instala y sube al fork.' -Force | Out-Null
    Write-Host "Tarea '$TaskName' registrada: todos los dias a las $At (o al prender la PC si estaba apagada) y al iniciar sesion. Script: $dest"
    return
}

# ------------------------------------------------------------------ utilidades
function Log([string]$msg) { Write-Host ("{0:HH:mm:ss} {1}" -f (Get-Date), $msg) }

function Notify([string]$title, [string]$text) {
    if ($Quiet) { return }
    try {
        $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        $null = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]
        $esc = { param($s) [Security.SecurityElement]::Escape($s) }
        $uri = & $esc ([Uri]$LogFile).AbsoluteUri
        $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
        $xml.LoadXml("<toast activationType='protocol' launch='$uri'><visual><binding template='ToastGeneric'><text>$(& $esc $title)</text><text>$(& $esc $text)</text></binding></visual></toast>")
        $appId = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show([Windows.UI.Notifications.ToastNotification]::new($xml))
    } catch { Log "No se pudo mostrar la notificacion: $($_.Exception.Message)" }
}

# git sin que PowerShell 5.1 convierta su stderr en errores; devuelve las lineas y deja el codigo en $script:rc
function G {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $out = & git -C $script:GitDir @args 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $old }
    $script:rc = $LASTEXITCODE
    foreach ($l in $out) { Write-Host "    $l" }
    return $out
}
function GitOk { $o = G @args; if ($script:rc) { throw "git $($args -join ' ') fallo (codigo $script:rc)" }; $o }
function GitQ {   # silencioso, devuelve la primera linea
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $o = & git -C $script:GitDir @args 2>$null } finally { $ErrorActionPreference = $old }
    $script:rc = $LASTEXITCODE; if ($o) { "$(@($o)[0])".Trim() } }

# comando largo (tests, gradle) por cmd.exe con su salida a un archivo aparte
function RunCmd([string]$name, [string]$cmdline, [string]$dir) {
    $out = Join-Path $LogDir "$stamp-$name.log"
    Log "==> $name (salida en $out)"
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { & cmd.exe /d /c "cd /d `"$dir`" && $cmdline > `"$out`" 2>&1" } finally { $ErrorActionPreference = $old }
    $code = $LASTEXITCODE
    Get-Content $out -Tail 12 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "    $_" }
    if ($code) { throw "$name fallo (codigo $code); ver $out" }
}

function Adb {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $o = & $script:adb -s $Serial @args 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $old }
    $script:rc = $LASTEXITCODE; $o }

function AdbAll {   # adb sin -s
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $o = & $script:adb @args 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $old }
    $script:rc = $LASTEXITCODE; $o }

# Los telefonos que el agente reconecta por Wi-Fi (Configuracion > Conexion del telefono > Wi-Fi ADB): si mDNS los ve
# y adb no los tiene, adb connect a la direccion y puerto que anuncian ahora. Nada fijo: salen de los telefonos que el
# agente recuerda (su propia reconexion automatica, de upstream); esto solo cubre el rato en que el agente no corre.
function Connect-RememberedPhones([string[]]$phones) {
    if (-not $phones) { return }
    $online = @(AdbAll devices | ForEach-Object { if ($_ -match '^(\S+)\s+device$') { $Matches[1] } })
    foreach ($line in (AdbAll mdns services)) {
        if ($line -notmatch '^adb-(?<serial>[A-Za-z0-9._-]+)-[A-Za-z0-9]+\s+_adb-tls-connect\._tcp\.?\s+(?<ep>\S+)$') { continue }
        $ser = $Matches.serial; $ep = $Matches.ep
        if ($phones -notcontains $ser -or $online -contains $ep -or ($online | Where-Object { $_ -like "adb-$ser-*" })) { continue }
        Log "Reconectando $ser por Wi-Fi en $ep"
        AdbAll connect $ep | ForEach-Object { Write-Host "    $_" }
    }
}

# El telefono a actualizar: -Serial; si no, el "Telefono a usar" del agente; si no hay, el conectado que tenga PhoneBox.
# Espera hasta ~90 s (al iniciar sesion el agente puede estar reconectando el Wi-Fi).
function Find-Phone {
    if ($Serial) { return $Serial }
    $cfg = $null
    try { $cfg = Get-Content (Join-Path $env:APPDATA 'PhoneBox\config.json') -Raw -Encoding UTF8 | ConvertFrom-Json } catch { }
    $want = if ($cfg -and $cfg.deviceSerial) { "$($cfg.deviceSerial)".Trim() } else { '' }
    # los telefonos recordados por el agente (Wi-Fi ADB > "Recordar este telefono"; wifi-adb-phones.json, sin secretos)
    $phones = @()
    try {
        $remembered = Get-Content (Join-Path $env:APPDATA 'PhoneBox\wifi-adb-phones.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $phones = @($remembered | Where-Object { $_.hwSerial -and -not $_.disconnected } | ForEach-Object { "$($_.hwSerial)" })
    } catch { }
    for ($i = 0; $i -lt 9; $i++) {
        $online = @(AdbAll devices | ForEach-Object { if ($_ -match '^(\S+)\s+device$') { $Matches[1] } })
        if ($want -and $online -contains $want) { return $want }
        # un "Telefono a usar" por Wi-Fi con el puerto viejo (ip:puerto) no vuelve: despues de 30 s vale el que tenga PhoneBox
        if (-not $want -or $i -ge 3) {
            $withApp = @($online | Where-Object { (AdbAll -s $_ shell pm path $Package) -match '^package:' })
            if ($withApp.Count -gt 1) { Log "Hay varios telefonos con PhoneBox ($($withApp -join ', ')): uso $($withApp[0]). Elegi uno en Configuracion > Telefono a usar." }
            if ($withApp) { return $withApp[0] }
        }
        Connect-RememberedPhones $phones
        Start-Sleep 10
    }
    return $null
}

function PhoneApp {
    $d = Adb shell dumpsys package $Package
    [pscustomobject]@{
        Version = (($d | Select-String -Pattern 'versionName=(\S+)' | Select-Object -First 1).Matches.Groups[1].Value)
        Updated = (($d | Select-String -Pattern 'lastUpdateTime=(.+)$' | Select-Object -First 1).Matches.Groups[1].Value)
    }
}
function AgentVersion { try { (Invoke-RestMethod http://127.0.0.1:8765/api/info -TimeoutSec 5).version } catch { $null } }

function Load-State { if (Test-Path $StateFile) { Get-Content $StateFile -Raw | ConvertFrom-Json } else { [pscustomobject]@{} } }
function Save-State($s) { $s | ConvertTo-Json | Set-Content -Encoding UTF8 $StateFile }

function Push-Fork([string]$newTip, [string]$originOld) {
    $script:GitDir = $RepoDir
    $problems = @()
    $up = GitQ rev-parse upstream/main
    G push origin "${up}:refs/heads/main" | Out-Null
    if ($script:rc) { $problems += 'main' }
    G push origin 'refs/tags/v*:refs/tags/v*' | Out-Null
    if ($script:rc) { $problems += 'tags' }
    $lease = if ($originOld) { "--force-with-lease=refs/heads/${StackBranch}:$originOld" } else { '--force-with-lease' }
    G push $lease origin "${newTip}:refs/heads/$StackBranch" | Out-Null
    if ($script:rc) { $problems += $StackBranch }
    return $problems
}

# ------------------------------------------------------------------ una sola corrida a la vez
$mutex = New-Object Threading.Mutex($false, 'Local\PhoneBoxForkAutoUpdate')
if (-not $mutex.WaitOne(0)) {
    Write-Host 'Ya hay otra actualizacion corriendo.'
    if ($Manual) { Notify 'PhoneBox: ya se esta actualizando' 'Hay una actualizacion en curso; te aviso cuando termine.' }
    return
}
Start-Transcript -LiteralPath $LogFile | Out-Null
$wt = $null; $exit = 0
try {
    Get-ChildItem $LogDir -File | Where-Object LastWriteTime -lt (Get-Date).AddDays(-60) | Remove-Item -ErrorAction SilentlyContinue
    $script:GitDir = $RepoDir
    if (-not (Test-Path (Join-Path $RepoDir '.git'))) { throw "No encuentro el repo en $RepoDir" }
    $mode = if ($Check) { 'solo revisar' } elseif ($Rehearse) { 'ensayo (no instala ni sube)' } else { 'completo' }
    Log "PhoneBox fork auto-update, modo: $mode, rama de parches: $StackBranch"

    $oldTip = GitQ rev-parse --verify "refs/heads/$StackBranch"
    if (-not $oldTip) { throw "No existe la rama local $StackBranch" }

    Log '==> git fetch upstream / origin'
    G fetch upstream --tags --prune --quiet | Out-Null
    if ($script:rc) {
        Log 'Sin conexion con GitHub (fetch upstream fallo): se reintenta en la proxima corrida.'
        if ($Manual) { Notify 'PhoneBox: sin conexion' 'No pude llegar a GitHub para buscar versiones nuevas. Proba de nuevo en un rato.' }
        return
    }
    G fetch origin --prune --quiet | Out-Null

    # ultima version publicada en upstream (vX.Y.Z en upstream/main, sin pre-releases)
    $tags = @(& git -C $RepoDir tag -l 'v*' --merged upstream/main 2>$null | Where-Object { $_ -match '^\s*v(\d+)\.(\d+)\.(\d+)\s*$' } | ForEach-Object { $_.Trim() })
    if (-not $tags) { throw 'No encontre tags vX.Y.Z en upstream/main' }
    $tag = $tags | Sort-Object { [version]($_.TrimStart('v')) } | Select-Object -Last 1
    $current = GitQ describe --tags --abbrev=0 --match 'v*' $oldTip
    Log "Ultima version de upstream: $tag; tus parches estan sobre: $current"

    $null = GitQ merge-base --is-ancestor $tag $oldTip
    $upToDate = $script:rc -eq 0
    # con el boton: tambien instala parches nuevos de la rama que todavia no estan instalados
    $st0 = Load-State
    $pendingPatches = $Manual -and $upToDate -and $st0.installedTip -and $st0.installedTip -ne $oldTip
    if ($pendingPatches) { Log "Sin version nueva de upstream, pero $StackBranch tiene parches sin instalar: se instalan." }
    if ($upToDate -and -not $pendingPatches) {
        Log 'Sin version nueva: no se toca nada.'
        if ($Manual) { Notify 'PhoneBox: ya esta al dia' "Tenes la ultima version ($tag) con tus parches." }
        # una subida que quedo pendiente en una corrida anterior
        $st = Load-State
        if (-not $Check -and -not $Rehearse -and -not $NoPush -and $st.pushPending -and $st.newTip -eq $oldTip) {
            Log '==> Reintentando la subida al fork que habia quedado pendiente'
            $p = Push-Fork $oldTip $st.originOld
            if ($p) { Log "Sigue pendiente: $($p -join ', ')" } else { $st.pushPending = $false; Save-State $st; Log 'Subida al fork completa.' }
        }
        return
    }
    if ($Check) { Log "Hay version nueva ($tag). Modo -Check: no se hizo nada."; return }

    # ---------------------------------------------------------------- chequeos previos
    $script:adb = @((Get-Command adb -ErrorAction SilentlyContinue).Source, 'C:\adb\adb.exe',
        "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe") + @(Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -Directory -Filter 'Google.PlatformTools*' -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName 'platform-tools\adb.exe' }) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $script:adb) { throw 'No encuentro adb' }
    $env:Path = (Split-Path $script:adb) + ';' + $env:Path   # install.ps1 lo busca en el PATH
    foreach ($tool in 'dotnet', 'java') { if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "Falta $tool" } }
    $localProps = Join-Path $RepoDir 'android\local.properties'
    if (-not (Test-Path $localProps)) { throw "Falta $localProps (ruta del Android SDK)" }
    if (-not $Rehearse) {
        $found = Find-Phone
        if (-not $found) {
            Log 'No encontre el telefono por ADB (ni USB ni Wi-Fi): se reintenta en la proxima corrida.'
            Notify 'PhoneBox: version nueva esperando' "Hay PhoneBox $tag pero el telefono no esta conectado por ADB (USB o Wi-Fi). Revisa que tenga la depuracion inalambrica activada. Se reintenta en la proxima corrida."
            return
        }
        $Serial = $found
        Log "Telefono: $Serial"
    }
    $gitDirPath = GitQ rev-parse --absolute-git-dir
    foreach ($busy in 'rebase-merge', 'rebase-apply', 'MERGE_HEAD', 'CHERRY_PICK_HEAD') {
        if (Test-Path (Join-Path $gitDirPath $busy)) { throw "El repo tiene un $busy a medias; terminalo antes de actualizar." }
    }
    $headBranch = GitQ symbolic-ref --short -q HEAD
    if ($headBranch -eq $StackBranch -and (GitQ status --porcelain --untracked-files=no)) {
        throw "Tenes cambios sin commitear en $StackBranch; commitealos o guardalos antes de actualizar."
    }

    # ---------------------------------------------------------------- rebase en una copia aparte
    $oldBase = GitQ merge-base $oldTip upstream/main
    $wt = Join-Path $WorkRoot "work-$stamp"
    Log "==> Copia de trabajo en $wt"
    GitOk worktree add --detach $wt $oldTip | Out-Null
    Copy-Item $localProps (Join-Path $wt 'android\local.properties')
    $script:GitDir = $wt
    Log "==> Rebase de tus parches ($oldBase..$StackBranch) sobre $tag"
    G rebase --onto $tag $oldBase | Out-Null
    if ($script:rc) {
        $files = (& git -C $wt diff --name-only --diff-filter=U 2>$null) -join ', '
        G rebase --abort | Out-Null
        throw "Conflicto al rebasear sobre $tag en: $files"
    }
    $newTip = GitQ rev-parse HEAD
    G log --oneline "$tag..HEAD" | Out-Null

    # los textos se cargan en orden: un <script> sin defer en el panel (una mezcla mal resuelta) corre antes que los idiomas
    # y deja claves sueltas como panel.hue.title en vez de los textos
    $index = (& git -C $wt show 'HEAD:android/app/src/main/assets/www/index.html' 2>$null) -join "`n"
    if ($index -match '<script src="([^"]+)"') { throw "index.html carga $($Matches[1]) sin defer: los textos del panel saldrian sin traducir." }

    # ajustes nuevos de upstream: se marcan solos con la insignia celeste ("nueva funcion") en Configuracion
    $bindsOf = { param($rev) $t = (& git -C $wt show "${rev}:agent/PhoneBox.Agent/settings.html" 2>$null) -join "`n"; [regex]::Matches($t, 'data-bind="([^"]+)"') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique }
    $newBinds = @(Compare-Object @(& $bindsOf $oldBase) @(& $bindsOf $tag) | Where-Object SideIndicator -eq '=>' | ForEach-Object InputObject)
    Log "Ajustes nuevos de upstream (insignia celeste en Configuracion): $($newBinds.Count) $(if ($newBinds) { '- ' + ($newBinds -join ', ') })"
    $fork = (& git -C $wt show 'HEAD:agent/PhoneBox.Agent/settings.html' 2>$null) -join "`n"
    if ($fork -notmatch 'const NEW_KEY = ''pb-new-seen''') { Log 'AVISO: no encontre el codigo de las insignias "nueva funcion" en settings.html.' }

    # ---------------------------------------------------------------- tests y build
    RunCmd 'tests' 'dotnet test agent\PhoneBox.Agent.Tests --nologo -v q' $wt
    RunCmd 'apk' "`"$wt\android\gradlew.bat`" assembleGithubRelease --console=plain -q" (Join-Path $wt 'android')
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & cmd.exe /d /c "cd /d `"$wt\android`" && .\gradlew.bat --stop >nul 2>&1"; & dotnet build-server shutdown *> $null
    $ErrorActionPreference = $old
    $apk = Join-Path $wt 'android\app\build\outputs\apk\github\release\app-github-release.apk'
    if (-not (Test-Path $apk)) { throw "No se genero $apk" }
    $wantAgent = ([regex]::Match((Get-Content (Join-Path $wt 'agent\PhoneBox.Agent\PhoneBox.Agent.csproj') -Raw), '<Version>([^<]+)</Version>')).Groups[1].Value
    $wantApp = ([regex]::Match((Get-Content (Join-Path $wt 'android\app\build.gradle.kts') -Raw), 'versionName\s*=\s*"([^"]+)"')).Groups[1].Value
    Log "Compilado: agente $wantAgent, app $wantApp"

    if ($Rehearse) { Log "ENSAYO OK: $tag + tus parches rebasea, pasa los tests y compila. No se instalo ni se subio nada."; return }

    # ---------------------------------------------------------------- backup (recien ahora: un conflicto, un test o un build que falla no dejan una copia por corrida)
    $script:GitDir = $RepoDir
    $day = Get-Date -Format 'yyyyMMdd-HHmm'
    if (-not $Rehearse) {
        Log '==> Backup'
        GitOk branch -f "backup/$day-$StackBranch" $oldTip | Out-Null
        $mainTip = GitQ rev-parse --verify -q refs/heads/main
        if ($mainTip) { GitOk branch -f "backup/$day-main" $mainTip | Out-Null }
        $bk = Join-Path $BackupRoot "$day-autoupdate-$tag"
        New-Item -ItemType Directory -Force -Path $bk | Out-Null
        Copy-Item (Join-Path $env:APPDATA 'PhoneBox') (Join-Path $bk 'PhoneBox-config') -Recurse -Force
        Copy-Item (Join-Path $env:LOCALAPPDATA 'PhoneBox\app') (Join-Path $bk 'app') -Recurse -Force
        $ks = Join-Path $env:USERPROFILE '.android\debug.keystore'
        if (Test-Path $ks) { Copy-Item $ks $bk }
        $apkPath = ((Adb shell pm path $Package) | Select-String '^package:(.+)$' | Select-Object -First 1).Matches.Groups[1].Value
        if ($apkPath) { Adb pull $apkPath.Trim() (Join-Path $bk 'PhoneBox-instalado.apk') | Out-Null }
        $before = PhoneApp
        $agentBefore = AgentVersion
        Log "Backup en $bk (agente $agentBefore, app del telefono $($before.Version)). Contiene secretos: no lo compartas."
    }

    # ---------------------------------------------------------------- instalar y verificar
    Log '==> Instalando con scripts\install.ps1 -Apk -Autostart'
    $installError = $null
    try { & (Join-Path $wt 'scripts\install.ps1') -Apk -Autostart -Serial $Serial } catch { $installError = $_; Log "install.ps1 termino con: $($_.Exception.Message)" }
    Start-Sleep 5
    $after = PhoneApp; $agentNow = AgentVersion
    Log "Despues: agente $agentNow, app del telefono $($after.Version) ($($after.Updated))"
    $agentOk = $agentNow -eq $wantAgent
    $phoneOk = $after.Version -eq $wantApp -and $after.Updated -ne $before.Updated
    if (-not ($agentOk -and $phoneOk)) {
        Log '==> Instalacion incompleta: vuelvo a poner el agente anterior'
        Get-Process PhoneBoxAgent -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep 1
        Copy-Item (Join-Path $bk 'app\*') (Join-Path $env:LOCALAPPDATA 'PhoneBox\app') -Recurse -Force
        Start-Process (Join-Path $env:LOCALAPPDATA 'PhoneBox\app\PhoneBoxAgent.exe') -WorkingDirectory (Join-Path $env:LOCALAPPDATA 'PhoneBox\app')
        if ($phoneOk) {
            Log 'La app del telefono si se actualizo: intento volver a la anterior'
            Adb install -r -d (Join-Path $bk 'PhoneBox-instalado.apk') | ForEach-Object { Write-Host "    $_" }
        }
        throw "La instalacion no quedo bien (agente: $agentNow, se esperaba $wantAgent; telefono: $($after.Version), se esperaba $wantApp). $($installError)"
    }

    # ---------------------------------------------------------------- ramas locales y fork
    $script:GitDir = $RepoDir
    Log "==> Rama $StackBranch -> $newTip"
    if ($headBranch -eq $StackBranch) { GitOk reset --keep $newTip | Out-Null } else { GitOk branch -f $StackBranch $newTip | Out-Null }
    if ($headBranch -ne 'main') { G branch -f main upstream/main | Out-Null }
    $originOld = GitQ rev-parse --verify -q "refs/remotes/origin/$StackBranch"
    $problems = @()
    if ($NoPush) { Log 'Modo -NoPush: no se sube nada al fork.' }
    else {
        Log '==> Subiendo al fork (main, tags y rama de parches con --force-with-lease)'
        $problems = @(Push-Fork $newTip $originOld)
        if ($problems) { Log "No se pudo subir: $($problems -join ', '). Se reintenta en la proxima corrida." }
    }
    $st = [pscustomobject]@{ lastTag = $tag; newTip = $newTip; installedTip = $newTip; originOld = $originOld
        pushPending = [bool]$problems; at = (Get-Date).ToString('s') }
    Save-State $st

    # el script se actualiza con la version que trae la rama de parches
    $self = Join-Path $wt 'tools\fork-autoupdate.ps1'
    $installed = Join-Path $WorkRoot 'fork-autoupdate.ps1'
    if ((Test-Path $self) -and (Test-Path $installed)) { Copy-Item $self $installed -Force }

    $extra = if ($newBinds) { " $($newBinds.Count) ajustes nuevos con insignia celeste." } else { '' }
    $pushNote = if ($NoPush) { '' } elseif ($st.pushPending) { ' (falta subir al fork; se reintenta)' } else { '' }
    Log "LISTO: PhoneBox $tag con tus parches instalado en la PC y el telefono.$extra$pushNote"
    Notify "PhoneBox actualizado a $tag" "Tus parches siguen puestos, en la PC y en el telefono.$extra$pushNote"
} catch {
    $exit = 1
    Log "ERROR: $($_.Exception.Message)"
    Log 'No se cambio nada de tus ramas ni de lo instalado (salvo lo que diga arriba).'
    Notify 'PhoneBox: la actualizacion fallo' "$($_.Exception.Message) Todo quedo como estaba. Toca para ver el log."
} finally {
    if ($wt -and (Test-Path $wt)) {
        $script:GitDir = $RepoDir
        $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & git -C $RepoDir worktree remove --force $wt 2>$null | Out-Null
        $ErrorActionPreference = $old
        if (Test-Path $wt) { Remove-Item $wt -Recurse -Force -ErrorAction SilentlyContinue }
        & git -C $RepoDir worktree prune 2>$null | Out-Null
    }
    Stop-Transcript | Out-Null
    $mutex.ReleaseMutex()
}
exit $exit
