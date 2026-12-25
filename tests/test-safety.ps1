param(
    [string]$BaseUrl = "http://localhost:2222",
    [string]$SeedPassword = "admin",
    [string]$SftpPassword = "Sftp-Geheim-2026",
    [string]$FtpPassword = "Ftp-Geheim-2026",
    [string]$SmbPassword = "Smb-Geheim-2026",
    [string]$WebDavPassword = "Dav-Geheim-2026",
    [string]$Container = "matfile-dev",
    [string]$Compose = "$PSScriptRoot\..\docker-compose.dev.yml",
    # Namen der Gegenstellen-Container; im Teststack lauten sie matfile-test-*
    [string]$RemotePrefix = "matfile"
)

# Geht irgendwo eine Datei verloren? Ueberschreiben, verschieben, loeschen und entpacken an echten Gegenstellen -
# geprueft wird jedes Mal in den Containern selbst, was wirklich auf der Platte liegt.

$ErrorActionPreference = "Stop"
. "$PSScriptRoot\_helpers.ps1"
$results = @()

function Add-Result([string]$name, [bool]$ok, [string]$detail) {
    $script:results += [pscustomobject]@{ Test = $name; OK = $ok; Detail = $detail }
    $mark = if ($ok) { "OK  " } else { "FAIL" }
    Write-Host "$mark  $name  $detail"
}

# Docker schreibt Fortschritt auf stderr - das darf den Test nicht abbrechen.
function Invoke-Docker {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & docker @args 2>&1 } finally { $ErrorActionPreference = $previous }
}

function Api([string]$method, [string]$path, $body) { return Send-MatJson $method "$BaseUrl$path" $admin $body }

function Wait-Job([string]$token, [int]$timeoutSeconds = 60) {
    for ($i = 0; $i -lt $timeoutSeconds * 4; $i++) {
        $job = (Api GET '/api/jobs').Data | Where-Object { $_.token -eq $token }
        if ($job -and $job.status -ne 'Pending' -and $job.status -ne 'Running') { return $job }
        Start-Sleep -Milliseconds 250
    }
    return @{ status = 'Zeit abgelaufen' }
}

# Startet einen Job und liefert seinen Stand am Ende - oder den Code der Absage.
function Run-Job([string]$path, $body) {
    $answer = Api POST $path $body
    if ($answer.Status -ne 200) { return "$($answer.Status) $($answer.Data.error)" }
    return (Wait-Job $answer.Data.token).status
}

function Names([long]$rootId, [string]$path) {
    return @((Api GET "/api/fs/list?rootId=$rootId&path=$(Enc $path)").Data.entries | ForEach-Object { $_.name })
}

function Upload([long]$rootId, [string]$path, [string]$name, [string]$text, [bool]$overwrite) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
    $begin = Api POST '/api/fs/upload/begin' @{ rootId = $rootId; path = $path; name = $name; size = $bytes.Length; overwrite = $overwrite }
    if ($begin.Status -ne 200) { return "$($begin.Status) $($begin.Data.error)" }
    Invoke-WebRequest "$BaseUrl/api/fs/upload/chunk?uploadId=$($begin.Data.uploadId)&offset=0" -Method Post -WebSession $admin -UseBasicParsing -Body $bytes -ContentType 'application/octet-stream' | Out-Null
    $finish = Api POST "/api/fs/upload/finish?uploadId=$($begin.Data.uploadId)"
    if ($finish.Status -ne 200) { return "$($finish.Status) $($finish.Data.error)" }
    return 'ok'
}

# --- Gegenstellen starten -------------------------------------------------
Invoke-Docker compose -f $Compose --profile testing up -d sftp ftp smb webdav | Out-Null
foreach ($name in 'sftp', 'ftp', 'smb', 'webdav') {
    for ($i = 0; $i -lt 60; $i++) {
        if ((Invoke-Docker inspect -f '{{.State.Running}}' "$RemotePrefix-$name" | Out-String).Trim() -eq 'true') { break }
        Start-Sleep -Milliseconds 500
    }
}
Start-Sleep -Seconds 3

# Wo die Dateien eines Speicherorts wirklich liegen, und wem sie dort gehoeren.
$disk = [ordered]@{
    'Lokal'  = @{ Container = $Container; Folder = '/storage/lokal'; Owner = '' }
    'SFTP'   = @{ Container = "$RemotePrefix-sftp"; Folder = '/home/matfile/upload'; Owner = 'matfile' }
    'FTP'    = @{ Container = "$RemotePrefix-ftp"; Folder = '/ftp/matfile'; Owner = 'matfile' }
    'SMB'    = @{ Container = "$RemotePrefix-smb"; Folder = '/share'; Owner = 'matfile' }
    'WebDAV' = @{ Container = "$RemotePrefix-webdav"; Folder = '/var/lib/dav/data'; Owner = 'www-data' }
}

# Ein Befehl im Ordner des Speicherorts, dort wo er liegt. Zeilen werden mit | verbunden. INHALT nennt, was im Ordner liegt -
# ohne den Papierkorb, den der Samba-Server selbst anlegt.
function On-Disk([string]$name, [string]$command) {
    $place = $disk[$name]
    $command = $command.Replace('INHALT', '{ ls -A | grep -vxF .deleted || true; }')
    $own = if ($place.Owner) { "; chown -hR $($place.Owner) . 2>/dev/null" } else { '' }
    $output = Invoke-Docker exec -u 0 $place.Container sh -c "mkdir -p $($place.Folder) && cd $($place.Folder) && { $command; }$own"
    return (@($output | ForEach-Object { "$_".Trim() } | Where-Object { $_ }) -join '|')
}

foreach ($name in $disk.Keys) { On-Disk $name "rm -rf ./* 2>/dev/null; chmod 777 ." | Out-Null }
On-Disk 'Lokal' "mkdir -p innen ../fehlt" | Out-Null

$admin = New-MatSession
$r = Connect-Mat $BaseUrl $admin 'admin' $SeedPassword
Add-Result "Administrator angemeldet" ($r.BaseResponse.ResponseUri.AbsolutePath -eq '/') $r.BaseResponse.ResponseUri.AbsolutePath

$id = @{}
foreach ($place in @(
        @{ name = 'Lokal'; type = 'Local'; path = '/storage/lokal' },
        @{ name = 'Innen'; type = 'Local'; path = '/storage/lokal/innen' },
        @{ name = 'Fehlt'; type = 'Local'; path = '/storage/fehlt' },
        @{ name = 'SFTP'; type = 'Sftp'; path = '/upload'; host = 'sftp'; port = 22; username = 'matfile'; password = $SftpPassword },
        @{ name = 'FTP'; type = 'Ftp'; path = '/ftp/matfile'; host = 'ftp'; port = 21; username = 'matfile'; password = $FtpPassword },
        @{ name = 'SMB'; type = 'Smb'; path = ''; host = 'smb'; port = 445; share = 'daten'; username = 'matfile'; password = $SmbPassword },
        @{ name = 'Server'; type = 'Smb'; path = ''; host = 'smb'; port = 445; share = ''; username = 'matfile'; password = $SmbPassword },
        @{ name = 'WebDAV'; type = 'WebDav'; path = ''; url = 'http://webdav'; username = 'matfile'; password = $WebDavPassword })) {
    $saved = New-MatRoot $BaseUrl $admin $place
    if ($saved.Status -ne 200) { Add-Result "Speicherort $($place.name) angelegt" $false "status=$($saved.Status) $($saved.Raw)" }
}
foreach ($root in (Api GET '/api/fs/roots').Data) { $id[$root.name] = [long]$root.id }
On-Disk 'Lokal' "rm -rf innen ../fehlt" | Out-Null

# --- Dasselbe an jedem Speicherort ----------------------------------------
foreach ($name in $disk.Keys) {
    # Ueberschreiben ersetzt den Inhalt und laesst nichts Verstecktes zurueck.
    On-Disk $name "echo 'die alte Fassung mit mehr Text' > brief.txt; chmod 664 brief.txt" | Out-Null
    $kept = Upload $id[$name] '' 'brief.txt' 'neu' $false
    $sent = Upload $id[$name] '' 'brief.txt' 'die neue' $true
    $state = On-Disk $name "cat brief.txt; echo; INHALT"
    Add-Result "${name}: Ueberschreiben ersetzt die Datei ganz" ($kept -match '^409' -and $sent -eq 'ok' -and $state -eq 'die neue|brief.txt') "$kept $sent $state"

    # Ein Ordner gleichen Namens wird dafuer nie geloescht.
    On-Disk $name "mkdir brief && echo wichtig > brief/a.txt" | Out-Null
    $folder = Upload $id[$name] '' 'brief' 'x' $true
    $state = On-Disk $name "cat brief/a.txt"
    Add-Result "${name}: Ein Ordner wird nicht ueberschrieben" ($folder -match '^409' -and $state -eq 'wichtig') "$folder $state"

    # Nur die Schreibweise geaendert: die Datei bleibt da, unter dem neuen Namen.
    $renamed = Api POST '/api/fs/rename' @{ rootId = $id[$name]; path = 'brief.txt'; newName = 'Brief.TXT' }
    $state = On-Disk $name "INHALT; cat Brief.TXT"
    Add-Result "${name}: Nur Gross und Klein geaendert" ($renamed.Status -eq 200 -and $state -eq 'Brief.TXT|brief|die neue') "$($renamed.Status) $state"

    # Zeichen, die FTP-Programme gern verschlucken.
    $odd = 'Rabatt 50% a..b;c.txt'
    $sent = Upload $id[$name] '' $odd 'Rabatt' $false
    $listed = (Names $id[$name] '') -contains $odd
    $removed = Run-Job '/api/fs/delete' @{ rootId = $id[$name]; paths = @($odd) }
    $state = On-Disk $name "INHALT"
    Add-Result "${name}: Prozent, Strichpunkt und Punkte im Namen" ($sent -eq 'ok' -and $listed -and $removed -eq 'Completed' -and $state -eq 'Brief.TXT|brief') "$sent $listed $removed $state"

    On-Disk $name "rm -rf ./*" | Out-Null
}

# --- Ordner zwischen den Speicherorten verschieben --------------------------
$tree = "mkdir -p reise/bilder/leer && echo eins > reise/a.txt && head -c 3000000 /dev/zero > reise/bilder/gross.bin && printf '' > reise/leer.txt"
$look = "cd reise 2>/dev/null && cat a.txt && wc -c < bilder/gross.bin && wc -c < leer.txt && ls -d bilder/leer"
$whole = 'eins|3000000|0|bilder/leer'
$order = @($disk.Keys)
On-Disk $order[0] $tree | Out-Null
for ($i = 0; $i -lt $order.Count; $i++) {
    $from = $order[$i]; $to = $order[($i + 1) % $order.Count]
    $moved = Run-Job '/api/fs/transfer' @{ sourceRootId = $id[$from]; paths = @('reise'); targetRootId = $id[$to]; targetPath = ''; move = $true; overwrite = $false }
    $there = On-Disk $to $look
    $left = On-Disk $from "INHALT"
    Add-Result "$from nach ${to}: Ordner ganz verschoben" ($moved -eq 'Completed' -and $there -eq $whole -and $left -eq '') "$moved $there Rest=$left"
}

# --- Links ------------------------------------------------------------------
On-Disk 'FTP' "mkdir -p ../ziel/tief && echo wichtig > ../ziel/a.txt && echo tief > ../ziel/tief/b.txt; chown -R matfile ../ziel; ln -s ../ziel verweis; mkdir projekt; ln -s ../../ziel projekt/daten; ln -s ../../ziel/a.txt projekt/datei; echo b > projekt/b.txt" | Out-Null
$link = Run-Job '/api/fs/delete' @{ rootId = $id['FTP']; paths = @('verweis') }
$folder = Run-Job '/api/fs/delete' @{ rootId = $id['FTP']; paths = @('projekt') }
$state = On-Disk 'FTP' "INHALT; cat ../ziel/a.txt ../ziel/tief/b.txt"
Add-Result "FTP: Link und Ordner mit Links geloescht, Ziel bleibt" ($link -eq 'Completed' -and $folder -eq 'Completed' -and $state -eq 'wichtig|tief') "$link $folder $state"

On-Disk 'Lokal' "mkdir -p /geheim/schluessel aussen; echo geheim > /geheim/kennwort.txt; ln -s /geheim/schluessel b; ln -s b/../kennwort.txt boese; mkdir -p echt; echo inhalt > echt/e.txt; ln -s echt/e.txt zeiger.txt" | Out-Null
$evil = Send-MatJson GET "$BaseUrl/api/fs/download?rootId=$($id['Lokal'])&path=boese" $admin
Add-Result "Lokal: Link ueber einen Link und .. fuehrt nicht hinaus" ($evil.Status -ge 400 -and (Names $id['Lokal'] '') -notcontains 'boese') "status=$($evil.Status)"

$sent = Upload $id['Lokal'] '' 'zeiger.txt' 'neuer inhalt' $true
$state = On-Disk 'Lokal' "cat echt/e.txt; echo; readlink zeiger.txt"
Add-Result "Lokal: Ueberschreiben trifft die Datei hinter dem Link" ($sent -eq 'ok' -and $state -eq 'neuer inhalt|echt/e.txt') "$sent $state"
On-Disk 'Lokal' "rm -rf ./* /geheim" | Out-Null

On-Disk 'Lokal' "echo x > a.txt; chown 1234:1235 a.txt; chmod 640 a.txt; ln a.txt alt" | Out-Null
$sent = Upload $id['Lokal'] '' 'a.txt' 'y' $true
$state = On-Disk 'Lokal' "stat -c '%a %u:%g' a.txt; cat a.txt; echo; cat alt"
Add-Result "Lokal: Ueberschreiben tauscht in einem Zug, Besitzer und Rechte bleiben" ($sent -eq 'ok' -and $state -eq '640 1234:1235|y|x') "$sent $state"

# Ein Ordner-Link wandert selbst: am Ziel liegen die Dateien, an der Quelle fehlt nur der Link.
foreach ($name in 'SFTP', 'FTP') {
    On-Disk $name "rm -rf ./*; mkdir -p projekte/2026 && echo plan > projekte/2026/plan.txt && ln -s projekte/2026 aktuell" | Out-Null
    On-Disk 'Lokal' "rm -rf ./*" | Out-Null
    $moved = Run-Job '/api/fs/transfer' @{ sourceRootId = $id[$name]; paths = @('aktuell'); targetRootId = $id['Lokal']; targetPath = ''; move = $true; overwrite = $false }
    $state = On-Disk $name "INHALT; cat projekte/2026/plan.txt"
    $there = On-Disk 'Lokal' "cat aktuell/plan.txt"
    Add-Result "${name}: Verschobener Ordner-Link laesst sein Ziel in Ruhe" ($state -eq 'projekte|plan' -and $moved -eq 'Completed' -and $there -eq 'plan') "$moved $state $there"
    On-Disk $name "rm -rf ./*" | Out-Null
}

# --- Speicherorte, die ineinander liegen ------------------------------------
On-Disk 'Lokal' "rm -rf ./*; mkdir -p innen fotos; echo bild > innen/bild.jpg; echo bild > fotos/bild.jpg" | Out-Null
$into = Run-Job '/api/fs/transfer' @{ sourceRootId = $id['Lokal']; paths = @('innen'); targetRootId = $id['Innen']; targetPath = ''; move = $true; overwrite = $false }
$state = On-Disk 'Lokal' "find . -type f | sort"
Add-Result "Ordner in sich selbst ueber einen zweiten Speicherort" ($into -ne 'Completed' -and $state -eq './fotos/bild.jpg|./innen/bild.jpg') "$into $state"

$into = Run-Job '/api/fs/transfer' @{ sourceRootId = $id['Lokal']; paths = @('fotos'); targetRootId = $id['Innen']; targetPath = ''; move = $true; overwrite = $false }
$state = On-Disk 'Lokal' "find . -type f | sort"
Add-Result "Daneben liegender Ordner kommt an" ($into -eq 'Completed' -and $state -eq './innen/bild.jpg|./innen/fotos/bild.jpg') "$into $state"

# --- Was keine Datei ist, haelt die Warteschlange nicht an --------------------
On-Disk 'Lokal' "rm -rf ./*; mkdir -p mit innen; mkfifo mit/rohr; echo a > mit/a.txt; echo b > danach.txt" | Out-Null
$pipe = Run-Job '/api/fs/transfer' @{ sourceRootId = $id['Lokal']; paths = @('mit'); targetRootId = $id['SFTP']; targetPath = ''; move = $true; overwrite = $false }
$after = Run-Job '/api/fs/delete' @{ rootId = $id['Lokal']; paths = @('danach.txt') }
$state = On-Disk 'Lokal' "ls -A mit"
Add-Result "Lokal: Ein Rohr im Ordner haelt nichts an, die Quelle bleibt" ($pipe -eq 'Failed' -and $after -eq 'Completed' -and $state -match 'rohr') "$pipe $after $state"

# --- Archive ------------------------------------------------------------------
# u-Umlaut einmal zusammengesetzt, einmal zerlegt, und ein Name in zwei Schreibweisen.
Add-Type -AssemblyName System.IO.Compression
$memory = New-Object System.IO.MemoryStream
$archive = New-Object System.IO.Compression.ZipArchive $memory, ([System.IO.Compression.ZipArchiveMode]::Create), $true, ([System.Text.Encoding]::UTF8)
$twins = @(@("M$([char]0x00FC)ller.txt", 'eins'), @("Mu$([char]0x0308)ller.txt", 'zwei'), @('Bild.txt', 'drei'), @('bild.txt', 'vier'), @('bild.txt', 'fuenf'))
foreach ($twin in $twins) {
    $stream = $archive.CreateEntry($twin[0]).Open()
    $bytes = [System.Text.Encoding]::UTF8.GetBytes("$($twin[1])`n"); $stream.Write($bytes, 0, $bytes.Length); $stream.Dispose()
}
$archive.Dispose()
$zip = $memory.ToArray()

foreach ($name in $disk.Keys) {
    On-Disk $name "rm -rf ./*" | Out-Null
    $begin = Api POST '/api/fs/upload/begin' @{ rootId = $id[$name]; path = ''; name = 'zwillinge.zip'; size = $zip.Length; overwrite = $false }
    Invoke-WebRequest "$BaseUrl/api/fs/upload/chunk?uploadId=$($begin.Data.uploadId)&offset=0" -Method Post -WebSession $admin -UseBasicParsing -Body $zip -ContentType 'application/octet-stream' | Out-Null
    Api POST "/api/fs/upload/finish?uploadId=$($begin.Data.uploadId)" | Out-Null
    $job = Run-Job '/api/fs/extract' @{ rootId = $id[$name]; path = 'zwillinge.zip'; targetPath = '' }
    $state = On-Disk $name "cat zwillinge/* | sort"
    Add-Result "${name}: Zwillinge im Archiv bleiben alle erhalten" ($job -eq 'Completed' -and $state -eq 'drei|eins|fuenf|vier|zwei') "$job $state"
}

# --- Grenzen ------------------------------------------------------------------
$missing = Upload $id['Fehlt'] '' 'a.txt' 'x' $false
$state = (Invoke-Docker exec $Container sh -c "ls -d /storage/fehlt 2>/dev/null; true" | Out-String).Trim()
Add-Result "Ein fehlender Ordner wird nicht angelegt" ($missing -ne 'ok' -and $state -eq '') "$missing $state"

$hidden = Send-MatJson GET "$BaseUrl/api/fs/list?rootId=$($id['Server'])&path=$(Enc 'IPC$')" $admin
$shares = Names $id['Server'] ''
Add-Result "SMB-Server: versteckte Freigaben sind auch per Pfad zu" ($hidden.Status -eq 404 -and $shares -contains 'daten') "status=$($hidden.Status) $($shares -join ', ')"

$passed = @($results | Where-Object { $_.OK }).Count
Write-Host ""
Write-Host "Ergebnis: $passed/$($results.Count) bestanden"
if ($passed -ne $results.Count) { exit 1 }
