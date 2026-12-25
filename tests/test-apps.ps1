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

# Die Schnittstelle fuer Apps (/api/apps/v1) an echten Gegenstellen: ein Geraet meldet sich an und macht
# an jeder Art von Speicherort dasselbe - Bereiche lesen, in Stuecken hochladen, umbenennen, loeschen.

$ErrorActionPreference = "Stop"
. "$PSScriptRoot\_helpers.ps1"
Add-Type -AssemblyName System.Net.Http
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

$http = New-Object System.Net.Http.HttpClient
$http.Timeout = [TimeSpan]::FromMinutes(3)
$sha = [System.Security.Cryptography.SHA256]::Create()

function Hash([byte[]]$bytes) { return [BitConverter]::ToString($sha.ComputeHash($bytes)) }

# Ein Aufruf mit dem Schluessel des Geraets: Status, Koerper als JSON oder Bytes, Kopfzeilen.
function App([string]$method, [string]$path, $body, [hashtable]$headers) {
    $request = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::new($method)), "$BaseUrl/api/apps/v1$path"
    if ($script:key) { [void]$request.Headers.TryAddWithoutValidation('Authorization', "Bearer $($script:key)") }
    if ($headers) { foreach ($name in $headers.Keys) { [void]$request.Headers.TryAddWithoutValidation($name, [string]$headers[$name]) } }

    if ($body -is [byte[]]) {
        $request.Content = New-Object System.Net.Http.ByteArrayContent (, $body)
    } elseif ($null -ne $body) {
        $request.Content = New-Object System.Net.Http.StringContent ($body | ConvertTo-Json -Compress), ([System.Text.Encoding]::UTF8), 'application/json'
    }

    $response = $http.SendAsync($request).GetAwaiter().GetResult()
    $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    $data = $null
    if ("$($response.Content.Headers.ContentType)" -match 'json') { $data = [System.Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json }

    return @{
        Status = [int]$response.StatusCode; Data = $data; Bytes = $bytes
        ETag = "$($response.Headers.ETag)"; Length = $response.Content.Headers.ContentLength; Range = "$($response.Content.Headers.ContentRange)"
    }
}

function Names([string]$parentId) {
    return @((App GET "/files/items?limit=500&parentId=$parentId").Data.items | ForEach-Object { $_.name })
}

function Slice([byte[]]$bytes, [int]$from, [int]$count) {
    $part = New-Object byte[] $count
    [Array]::Copy($bytes, $from, $part, 0, $count)
    return , $part
}

# Loescht und wartet, falls daraus ein Job geworden ist.
function Remove-Item-App([string]$id) {
    $answer = App DELETE "/files/items/$id"
    if ($answer.Status -ne 202) { return $answer.Status }

    for ($i = 0; $i -lt 120; $i++) {
        $job = (App GET "/files/jobs/$($answer.Data.id)").Data
        if ($job.status -eq 'Completed') { return 204 }
        if ($job.status -eq 'Failed' -or $job.status -eq 'Cancelled') { return "$($job.status): $($job.message)" }
        Start-Sleep -Milliseconds 250
    }

    return 'Zeit abgelaufen'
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

Invoke-Docker exec "$RemotePrefix-sftp" sh -c "mkdir -p /home/matfile/upload && chown matfile /home/matfile/upload" | Out-Null
Invoke-Docker exec "$RemotePrefix-ftp" sh -c "rm -rf /ftp/matfile/* 2>/dev/null; chown -R matfile /ftp/matfile; mkdir -p /dev/shm/klein && chmod 777 /dev/shm/klein" | Out-Null
Invoke-Docker exec "$RemotePrefix-smb" sh -c "mkdir -p /share /share2; rm -rf /share/* /share2/* 2>/dev/null; chown -R matfile /share /share2" | Out-Null
Invoke-Docker exec "$RemotePrefix-webdav" sh -c "rm -rf /var/lib/dav/data/* 2>/dev/null; true" | Out-Null
Invoke-Docker exec $Container sh -c "rm -rf /storage/lokal && mkdir -p /storage/lokal && ln -s /etc /storage/lokal/hinaus && ln -s /data /storage/lokal/daten && chmod 777 /storage/lokal && mkdir -p /dev/shm/klein && chmod 777 /dev/shm/klein" | Out-Null

# --- Speicherorte ---------------------------------------------------------
$admin = New-MatSession
$r = Connect-Mat $BaseUrl $admin 'admin' $SeedPassword
Add-Result "Administrator angemeldet" ($r.BaseResponse.ResponseUri.AbsolutePath -eq '/') $r.BaseResponse.ResponseUri.AbsolutePath

$places = @(
    @{ name = 'Lokal'; type = 'Local'; path = '/storage/lokal'; sortOrder = 1 },
    @{ name = 'SFTP'; type = 'Sftp'; path = '/upload'; host = 'sftp'; port = 22; username = 'matfile'; password = $SftpPassword; sortOrder = 2 },
    @{ name = 'FTP'; type = 'Ftp'; path = '/ftp/matfile'; host = 'ftp'; port = 21; username = 'matfile'; password = $FtpPassword; sortOrder = 3 },
    @{ name = 'SMB'; type = 'Smb'; path = ''; host = 'smb'; port = 445; share = 'daten'; username = 'matfile'; password = $SmbPassword; sortOrder = 4 },
    @{ name = 'Server'; type = 'Smb'; path = ''; host = 'smb'; port = 445; share = ''; username = 'matfile'; password = $SmbPassword; sortOrder = 5 },
    @{ name = 'WebDAV'; type = 'WebDav'; path = ''; url = 'http://webdav'; username = 'matfile'; password = $WebDavPassword; sortOrder = 6 },
    @{ name = 'Klein'; type = 'Local'; path = '/dev/shm/klein'; sortOrder = 7 },
    @{ name = 'Klein FTP'; type = 'Ftp'; path = '/dev/shm/klein'; host = 'ftp'; port = 21; username = 'matfile'; password = $FtpPassword; sortOrder = 8 },
    @{ name = 'Kaputt'; type = 'Sftp'; path = '/upload'; host = 'gibtsnicht'; port = 22; username = 'x'; password = 'y'; sortOrder = 9 })
foreach ($place in $places) {
    $saved = New-MatRoot $BaseUrl $admin $place
    if ($saved.Status -ne 200) { Add-Result "Speicherort $($place.name) angelegt" $false "status=$($saved.Status) $($saved.Raw)" }
}

# --- Das Geraet meldet sich an -------------------------------------------
$start = App POST '/device/start' @{ client = 'matdrive-ios'; deviceName = 'iPhone Test' }
Add-Result "Geraet bekommt einen Code" ($start.Status -eq 200 -and $start.Data.userCode -match '^[A-Z]{4}-\d{4}$') "code=$($start.Data.userCode)"

$waiting = App POST '/device/poll' @{ deviceCode = $start.Data.deviceCode }
Add-Result "Geraet wartet auf die Person" ($waiting.Status -eq 202 -and $waiting.Data.code -eq 'authorization_pending') "status=$($waiting.Status)"

$page = Invoke-WebRequest "$BaseUrl/Account/Devices?code=$($start.Data.userCode)" -WebSession $admin -UseBasicParsing
Post-Form "$BaseUrl/api/apps/v1/device/form" $admin "__RequestVerificationToken=$(Enc (Get-MatToken $page.Content))&do=allow&code=$($start.Data.userCode)" | Out-Null
$done = App POST '/device/poll' @{ deviceCode = $start.Data.deviceCode }
$key = $done.Data.token
Add-Result "Geraet bekommt seinen Schluessel" ($done.Status -eq 200 -and $key -like 'mdk_*') "status=$($done.Status)"

$locations = App GET '/files/items'
Add-Result "Speicherorte in ihrer Reihenfolge" (
    (@($locations.Data.items | ForEach-Object { $_.name }) -join ',') -eq (@($places | ForEach-Object { $_.name }) -join ',')) (
    @($locations.Data.items | ForEach-Object { $_.name }) -join ', ')

# --- Dasselbe an jedem Speicherort ----------------------------------------
$random = New-Object System.Random 7
$small = New-Object byte[] 3000000; $random.NextBytes($small)
$large = New-Object byte[] 18000000; $random.NextBytes($large)
$largeHash = Hash $large
$umlaut = "Ablage $([char]0x00E4)$([char]0x00F6)$([char]0x00DF)"

foreach ($name in 'Lokal', 'SFTP', 'FTP', 'SMB', 'Server', 'WebDAV') {
    $place = $locations.Data.items | Where-Object { $_.name -eq $name }
    $root = App GET "/files/items?parentId=$($place.id)"

    if ($name -eq 'Server') {
        # Die Freigaben stehen fest, erst darin laesst sich arbeiten.
        $share = $root.Data.items | Where-Object { $_.name -eq 'daten' }
        $beside = App POST '/files/folders' @{ parentId = $place.id; name = 'Neben' }
        $gone = App DELETE "/files/items/$($share.id)"
        Add-Result "${name}: Freigaben stehen fest" (
            $null -ne $share -and @($root.Data.can) -notcontains 'delete' -and $beside.Status -eq 403 -and $gone.Status -eq 403) "neben=$($beside.Status) loeschen=$($gone.Status)"
        $hit = @((App GET "/files/search?q=daten&parentId=$($place.id)").Data.items | Where-Object { $_.id -eq $share.id })
        Add-Result "${name}: Suchtreffer weiss, dass die Freigabe feststeht" ($hit.Count -eq 1 -and (@($hit[0].can) -join ',') -eq 'download,upload,createFolder') "can=$(@($hit[0].can) -join ',')"
        $place = $share
        $root = App GET "/files/items?parentId=$($place.id)"
    }

    Add-Result "${name}: alle Rechte gemeldet" ((@($root.Data.can) -join ',') -eq 'download,upload,createFolder,rename,delete') "can=$(@($root.Data.can) -join ',')"

    $folder = App POST '/files/folders' @{ parentId = $place.id; name = $umlaut }
    $again = App POST '/files/folders' @{ parentId = $place.id; name = $umlaut }
    Add-Result "${name}: Ordner angelegt" ($folder.Status -eq 201 -and $folder.Data.name -eq $umlaut) "status=$($folder.Status)"
    Add-Result "${name}: vergebener Name nennt das Element" ($again.Status -eq 409 -and $again.Data.current.id -eq $folder.Data.id) "status=$($again.Status)"
    $in = $folder.Data.id

    # Klammern stehen bei manchen WebDAV-Servern unveraendert in der Antwort: der Ordner darf sich nicht selbst enthalten.
    $brackets = App POST '/files/folders' @{ parentId = $in; name = 'Urlaub (2025)' }
    Add-Result "${name}: Ordner mit Klammern ist leer" ($brackets.Status -eq 201 -and (Names $brackets.Data.id).Count -eq 0) "$($brackets.Status) $((Names $brackets.Data.id) -join ', ')"

    # In einem Zug
    $one = App POST "/files/files?parentId=$in&name=bild.jpg" $small
    Add-Result "${name}: Datei in einem Zug" ($one.Status -eq 201 -and $one.Data.size -eq $small.Length -and $one.Data.contentType -eq 'image/jpeg') "status=$($one.Status) size=$($one.Data.size)"
    $file = "/files/items/$($one.Data.id)/content"

    $whole = App GET $file
    Add-Result "${name}: Inhalt stimmt" ($whole.Status -eq 200 -and (Hash $whole.Bytes) -eq (Hash $small)) "bytes=$($whole.Bytes.Length)"

    $middle = App GET $file $null @{ Range = 'bytes=2000000-2000999' }
    Add-Result "${name}: Bereich aus der Mitte" ($middle.Status -eq 206 -and (Hash $middle.Bytes) -eq (Hash (Slice $small 2000000 1000))) "status=$($middle.Status) $($middle.Range)"

    $tail = App GET $file $null @{ Range = 'bytes=-500'; 'If-Range' = $whole.ETag }
    Add-Result "${name}: Ende mit If-Range" ($tail.Status -eq 206 -and (Hash $tail.Bytes) -eq (Hash (Slice $small ($small.Length - 500) 500))) "status=$($tail.Status)"

    $behind = App GET $file $null @{ Range = "bytes=$($small.Length)-" }
    $same = App GET $file $null @{ 'If-None-Match' = $whole.ETag }
    $head = App HEAD $file
    Add-Result "${name}: 416, 304 und HEAD" (
        $behind.Status -eq 416 -and $same.Status -eq 304 -and $head.Status -eq 200 -and $head.Length -eq $small.Length) "$($behind.Status) $($same.Status) $($head.Status)"

    $listed = (App GET "/files/items?parentId=$in").Data.items | Where-Object { $_.name -eq 'bild.jpg' }
    Add-Result "${name}: Liste und Datei nennen denselben Stand" ($listed.eTag -eq $whole.ETag -and $listed.modifiedAt -eq $one.Data.modifiedAt) "$($listed.eTag) $($whole.ETag)"

    # In Stuecken, eines davon doppelt
    $upload = App POST '/files/uploads' @{ size = $large.Length; parentId = $in; name = 'gross.bin'; onConflict = 'Fail' }
    $piece = [int]$upload.Data.chunkBytes
    $url = "/files/uploads/$($upload.Data.id)"
    [void](App PUT "$url/chunk?offset=0" (Slice $large 0 $piece))
    $gap = App PUT "$url/chunk?offset=$($piece + 5)" (Slice $large 0 10)
    [void](App PUT "$url/chunk?offset=$piece" (Slice $large $piece $piece))
    $twice = App PUT "$url/chunk?offset=$piece" (Slice $large $piece $piece)
    $early = App POST "$url/finish"
    [void](App PUT "$url/chunk?offset=$(2 * $piece)" (Slice $large (2 * $piece) ($large.Length - 2 * $piece)))
    Add-Result "${name}: Luecke, doppeltes Stueck, zu frueher Abschluss" (
        $gap.Status -eq 400 -and $twice.Data.received -eq 2 * $piece -and $early.Status -eq 400) "$($gap.Status) received=$($twice.Data.received) $($early.Status)"
    Add-Result "${name}: vor dem Abschluss steht nichts im Ordner" ((Names $in) -notcontains 'gross.bin') ((Names $in) -join ', ')

    $finish = App POST "$url/finish"
    $second = App POST "$url/finish"
    $sent = App GET "/files/items/$($finish.Data.id)/content"
    Add-Result "${name}: Datei in Stuecken" ($finish.Status -eq 201 -and (Hash $sent.Bytes) -eq $largeHash) "status=$($finish.Status) bytes=$($sent.Bytes.Length)"
    Add-Result "${name}: Abschluss noch einmal gefragt" ($second.Status -eq 201 -and $second.Data.id -eq $finish.Data.id) "status=$($second.Status)"

    # Nie ueber eine andere Datei
    $taken = App POST "/files/files?parentId=$in&name=bild.jpg" ([byte[]](1, 2, 3))
    $both = App POST "/files/files?parentId=$in&name=bild.jpg&onConflict=Rename" ([byte[]](1, 2, 3))
    Add-Result "${name}: vergebener Name beim Hochladen" (
        $taken.Status -eq 409 -and $taken.Data.current.size -eq $small.Length -and $both.Status -eq 201 -and $both.Data.name -eq 'bild (2).jpg') "$($taken.Status) $($both.Data.name)"

    $nothing = App POST "/files/files?parentId=$in&name=leer.txt" (New-Object byte[] 0)
    $empty = App GET "/files/items/$($nothing.Data.id)/content"
    Add-Result "${name}: leere Datei" ($nothing.Status -eq 201 -and $empty.Status -eq 200 -and $empty.Bytes.Length -eq 0) "$($nothing.Status) $($empty.Status)"

    # Umbenennen, auch nur die Schreibweise
    $renamed = App POST "/files/items/$($one.Data.id)/rename" @{ name = 'foto.jpg' }
    $case = App POST "/files/items/$($renamed.Data.id)/rename" @{ name = 'Foto.jpg' }
    $clash = App POST "/files/items/$($case.Data.id)/rename" @{ name = 'gross.bin' }
    $old = App GET "/files/items/$($one.Data.id)"
    Add-Result "${name}: umbenannt" (
        $renamed.Status -eq 200 -and $case.Status -eq 200 -and (Names $in) -ccontains 'Foto.jpg' -and $clash.Status -eq 409 -and $old.Status -eq 404) (
        "$($renamed.Status) $($case.Status) $($clash.Status) $($old.Status) $((Names $in) -join ', ')")

    $found = App GET "/files/search?q=GROSS&parentId=$($place.id)"
    Add-Result "${name}: Suche" (@($found.Data.items).Count -eq 1 -and $found.Data.items[0].id -eq $finish.Data.id -and @($found.Data.items[0].can) -contains 'delete') "total=$($found.Data.total) partial=$($found.Data.isPartial)"

    # Aufraeumen: eine Datei, dann der Ordner mit allem darin
    $deleted = Remove-Item-App $case.Data.id
    $missing = App GET "/files/items/$($case.Data.id)/content"
    Add-Result "${name}: Datei geloescht" ($deleted -eq 204 -and $missing.Status -eq 404) "$deleted $($missing.Status)"
    $emptied = Remove-Item-App $in
    Add-Result "${name}: Ordner geloescht" ($emptied -eq 204 -and (Names $place.id) -notcontains $umlaut) "$emptied $((Names $place.id) -join ', ')"
}

# Kein Rest eines Uploads, nirgends
$rest = @(
    (Invoke-Docker exec $Container sh -c "find /storage/lokal/ -xdev -name '*.matfile-*'" | Out-String).Trim(),
    (Invoke-Docker exec "$RemotePrefix-sftp" sh -c "find /home/matfile -name '*.matfile-*'" | Out-String).Trim(),
    (Invoke-Docker exec "$RemotePrefix-ftp" sh -c "find /ftp/matfile -name '*.matfile-*'" | Out-String).Trim(),
    (Invoke-Docker exec "$RemotePrefix-smb" sh -c "find /share /share2 -name '*.matfile-*'" | Out-String).Trim(),
    (Invoke-Docker exec "$RemotePrefix-webdav" sh -c "find /var/lib/dav/data -name '*.matfile-*'" | Out-String).Trim()) | Where-Object { $_ }
Add-Result "Kein Rest eines Uploads" (@($rest).Count -eq 0) ($rest -join ', ')

# --- Links aus dem Speicherort hinaus ------------------------------------
function Id([long]$rootId, [string]$path) {
    return [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes("${rootId}:$path")).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$localId = [long](((Get-MatJson "$BaseUrl/api/fs/roots" $admin).Data | Where-Object { $_.name -eq 'Lokal' }).id)
$outside = foreach ($path in 'hinaus/passwd', 'daten/matfile.db', 'hinaus', '../../etc/passwd', '/etc/passwd') {
    (App GET "/files/items/$(Id $localId $path)/content").Status
    (App GET "/files/items?parentId=$(Id $localId $path)").Status
}
Add-Result "Kein Weg aus dem Speicherort hinaus" (@($outside | Where-Object { $_ -ne 404 }).Count -eq 0) ($outside -join ' ')
$write = App POST "/files/files?parentId=$(Id $localId 'daten')&name=fremd.txt" ([byte[]](1, 2, 3))
Add-Result "Auch nicht zum Schreiben" ($write.Status -eq 404) "status=$($write.Status)"

# --- Ein Link ist selbst gemeint, nie sein Ziel ----------------------------
Invoke-Docker exec "$RemotePrefix-sftp" sh -c "cd /home/matfile && rm -rf ziel && mkdir -p ziel upload/projekt && echo wichtig > ziel/a.txt && ln -s ../ziel upload/verweis && ln -s ../../ziel upload/projekt/daten && ln -s ../../ziel/a.txt upload/projekt/datei && echo b > upload/projekt/b.txt && chown -hR matfile ziel upload" | Out-Null
$sftpId = [long](((Get-MatJson "$BaseUrl/api/fs/roots" $admin).Data | Where-Object { $_.name -eq 'SFTP' }).id)
$moved = App POST "/files/items/$(Id $sftpId 'verweis')/rename" @{ name = 'anders' }
$state = (Invoke-Docker exec "$RemotePrefix-sftp" sh -c "cat /home/matfile/ziel/a.txt; readlink /home/matfile/upload/anders" | Out-String) -replace '\s+', ' '
Add-Result "SFTP: Link umbenannt, Ziel bleibt" ($moved.Status -eq 200 -and $state.Trim() -eq 'wichtig ../ziel') "$($moved.Status) $state"
$link = Remove-Item-App (Id $sftpId 'anders')
$tree = Remove-Item-App (Id $sftpId 'projekt')
$state = (Invoke-Docker exec "$RemotePrefix-sftp" sh -c "cat /home/matfile/ziel/a.txt; ls -A /home/matfile/upload" | Out-String) -replace '\s+', ' '
Add-Result "SFTP: Link und Ordner mit Links geloescht, Ziel bleibt" ($link -eq 204 -and $tree -eq 204 -and $state.Trim() -eq 'wichtig') "$link $tree $state"

Invoke-Docker exec $Container sh -c "cd /storage/lokal && head -c 5000 /dev/urandom > echt.bin && ln -s echt.bin zeiger.bin" | Out-Null
$real = App GET "/files/items/$(Id $localId 'echt.bin')/content"
$pointer = App GET "/files/items/$(Id $localId 'zeiger.bin')/content"
Add-Result "Link auf eine Datei liefert sie ganz" ($pointer.Status -eq 200 -and $pointer.Bytes.Length -eq 5000 -and (Hash $pointer.Bytes) -eq (Hash $real.Bytes)) "bytes=$($pointer.Bytes.Length)"

# --- Ein Leerzeichen am Ende ist ein anderer Name -------------------------
Invoke-Docker exec $Container sh -c "cd /storage/lokal && echo eins > 'a.txt' && echo zwei > 'a.txt '" | Out-Null
Invoke-Docker exec "$RemotePrefix-sftp" sh -c "cd /home/matfile/upload && echo eins > 'a.txt' && echo zwei > 'a.txt ' && chown matfile a*" | Out-Null
foreach ($name in 'Lokal', 'SFTP') {
    $place = $locations.Data.items | Where-Object { $_.name -eq $name }
    $spaced = (App GET "/files/items?parentId=$($place.id)").Data.items | Where-Object { $_.name -eq 'a.txt ' }
    $content = App GET "/files/items/$($spaced.id)/content"
    $gone = Remove-Item-App $spaced.id
    $left = @(Names $place.id | Where-Object { $_ -like 'a.txt*' })
    Add-Result "${name}: Leerzeichen am Ende" (
        [System.Text.Encoding]::ASCII.GetString($content.Bytes).Trim() -eq 'zwei' -and $gone -eq 204 -and $left.Count -eq 1 -and $left[0] -ceq 'a.txt') "$gone '$($left -join "','")'"
}

# --- Voller Datentraeger: /dev/shm eines Containers fasst 64 MB -----------
foreach ($full in @{ name = 'Klein'; container = $Container }, @{ name = 'Klein FTP'; container = "$RemotePrefix-ftp" }) {
    $tiny = $locations.Data.items | Where-Object { $_.name -eq $full.name }
    $status = 0; $stored = 0
    foreach ($i in 1..5) {
        $answer = App POST "/files/files?parentId=$($tiny.id)&name=voll$i.bin" $large
        if ($answer.Status -ne 201) { $status = $answer.Status; break }
        $stored++
    }
    $files = @((Invoke-Docker exec $full.container sh -c "find /dev/shm/klein -type f -size -17000k; find /dev/shm/klein -type f | wc -l" | Out-String).Trim() -split '\s+')
    Add-Result "$($full.name): voller Datentraeger" ($status -eq 507 -and $files.Count -eq 1 -and [int]$files[0] -eq $stored) "status=$status gespeichert=$stored dort=$($files -join ' ')"
    Invoke-Docker exec $full.container sh -c "rm -rf /dev/shm/klein" | Out-Null
}

# --- Ein Speicherort, der nicht antwortet ---------------------------------
$broken = $locations.Data.items | Where-Object { $_.name -eq 'Kaputt' }
$dead = App GET "/files/items?parentId=$($broken.id)"
Add-Result "Gegenstelle gibt es nicht" ($dead.Status -eq 503 -and $dead.Data.message) "status=$($dead.Status)"

$sftp = $locations.Data.items | Where-Object { $_.name -eq 'SFTP' }
[void](App GET "/files/items?parentId=$($sftp.id)")
Invoke-Docker stop -t 1 "$RemotePrefix-sftp" | Out-Null
$stopped = App GET "/files/items?parentId=$($sftp.id)"
Add-Result "Gegenstelle faellt aus" ($stopped.Status -eq 503) "status=$($stopped.Status)"
Invoke-Docker start "$RemotePrefix-sftp" | Out-Null
for ($i = 0; $i -lt 40 -and (App GET "/files/items?parentId=$($sftp.id)").Status -ne 200; $i++) { Start-Sleep -Milliseconds 500 }
Add-Result "Gegenstelle ist wieder da" ((App GET "/files/items?parentId=$($sftp.id)").Status -eq 200) ""

$everywhere = App GET '/files/search?q=zweite'
Add-Result "Suche ueberall sagt, dass einer fehlt" ($everywhere.Status -eq 200 -and $everywhere.Data.isPartial -eq $true) "partial=$($everywhere.Data.isPartial)"

# --- Ein Speicherort auf / zeigt MatFiles eigene Daten nicht ---------------
[void](New-MatRoot $BaseUrl $admin @{ name = 'Alles'; type = 'Local'; path = '/'; sortOrder = 10 })
$allId = [long](((Get-MatJson "$BaseUrl/api/fs/roots" $admin).Data | Where-Object { $_.name -eq 'Alles' }).id)
$hostname = App GET "/files/items/$(Id $allId 'etc/hostname')/content"
$secret = foreach ($path in 'data/matfile.db', 'storage/lokal/daten/matfile.db', 'proc/self/environ', 'proc/self/root/data/matfile.db', 'proc/1/environ') {
    (App GET "/files/items/$(Id $allId $path)/content").Status
}
$top = Names (Id $allId '')
Add-Result "Ueber / kommt niemand an die Daten von MatFile" (
    $hostname.Status -eq 200 -and @($secret | Where-Object { $_ -ne 404 }).Count -eq 0 -and $top -contains 'etc' -and $top -notcontains 'data' -and $top -notcontains 'proc') (
    "$($hostname.Status) $($secret -join ' ') $($top -join ',')")

# --- Protokoll und Trennen -----------------------------------------------
$log = Invoke-WebRequest "$BaseUrl/Admin/Activity" -WebSession $admin -UseBasicParsing
Add-Result "Protokoll nennt das Geraet" ($log.Content -match 'iPhone Test') ""

$out = App POST '/device/logout'
$after = App GET '/files/items'
Add-Result "Abgemeldet ist abgemeldet" ($out.Status -eq 204 -and $after.Status -eq 401) "$($out.Status) $($after.Status)"

Write-Host ""
$failed = @($results | Where-Object { -not $_.OK })
Write-Host "Ergebnis: $($results.Count - $failed.Count)/$($results.Count) bestanden"
if ($failed.Count -gt 0) { exit 1 }
