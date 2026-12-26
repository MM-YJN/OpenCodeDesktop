# Requires PowerShell 7. Run only against the pinned, separately downloaded CLI.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ExecutablePath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path -LiteralPath $ExecutablePath).Path
$expectedHash = 'B12B0613E9B4A491E5B12D90A5E9BBAE6D261FE9688C82BF73125A036963D399'
if ((Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash -ne $expectedHash) {
    throw 'Executable does not match the verified @opencode/cli-windows-x64 2.1.4 artifact.'
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force $output | Out-Null
$tempParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$scratch = Join-Path $tempParent ('ocd-wi020-' + [Guid]::NewGuid().ToString('N'))
if ($output.StartsWith($scratch, [StringComparison]::OrdinalIgnoreCase)) { throw 'Output must be outside scratch storage.' }
New-Item -ItemType Directory $scratch | Out-Null
$events = $null
$server = $null
$cases = [ordered]@{}
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(15)
$password = [Guid]::NewGuid().ToString('N')
$authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("opencode:$password"))

function Invoke-Probe([string] $Url, [string] $Authorization, [int] $TimeoutMs = 15000, [string] $Method = 'GET', [object] $Payload = $null) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $Url)
    if ($null -ne $Payload) { $request.Content = [Net.Http.StringContent]::new(($Payload | ConvertTo-Json -Depth 50 -Compress), [Text.Encoding]::UTF8, 'application/json') }
    $request.Headers.Accept.ParseAdd('application/json')
    $request.Headers.ConnectionClose = $true
    if ($Authorization) { $request.Headers.Add('Authorization', $Authorization) }
    $cancel = [Threading.CancellationTokenSource]::new($TimeoutMs)
    $response = $null
    try {
        $response = $client.SendAsync($request, $cancel.Token).GetAwaiter().GetResult()
        $body = $response.Content.ReadAsStringAsync($cancel.Token).GetAwaiter().GetResult()
        return [ordered]@{
            status = [int]$response.StatusCode
            contentType = [string]$response.Content.Headers.ContentType
            challenge = [string]$response.Headers.WwwAuthenticate
            retryAfter = [string]$response.Headers.RetryAfter
            body = $body
        }
    }
    catch {
        if ($cancel.IsCancellationRequested) { return [ordered]@{ failure = 'timeout' } }
        throw
    }
    finally {
        if ($response) { $response.Dispose() }
        $request.Dispose()
        $cancel.Dispose()
    }
}

try {
    $start = [Diagnostics.ProcessStartInfo]::new($executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = Join-Path $scratch 'workspace'
    New-Item -ItemType Directory $start.WorkingDirectory | Out-Null
    foreach ($key in @($start.Environment.Keys)) {
        if ($key.StartsWith('OPENCODE_') -or $key -match '(?i)(API_?KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL)') { $start.Environment.Remove($key) | Out-Null }
    }
    $isolated = @{
        XDG_DATA_HOME = "$scratch/data"; XDG_CONFIG_HOME = "$scratch/config"
        XDG_CACHE_HOME = "$scratch/cache"; XDG_STATE_HOME = "$scratch/state"
        TEMP = "$scratch/tmp"; TMP = "$scratch/tmp"; TMPDIR = "$scratch/tmp"
        OPENCODE_TEST_HOME = "$scratch/home"; OPENCODE_CONFIG_DIR = "$scratch/config/opencode"
        OPENCODE_CONFIG_PROJECT_DISABLE = '1'; OPENCODE_DISABLE_MODELS_FETCH = '1'
        OPENCODE_PASSWORD = $password
    }
    foreach ($directory in @('tmp', 'home', 'config/opencode')) {
        New-Item -ItemType Directory -Force (Join-Path $scratch $directory) | Out-Null
    }
    $fixtureStart = [Diagnostics.ProcessStartInfo]::new('node')
    $fixtureStart.UseShellExecute = $false
    $fixtureStart.CreateNoWindow = $true
    $fixtureStart.RedirectStandardOutput = $true
    $fixtureStart.ArgumentList.Add((Join-Path $PSScriptRoot 'task-provider-fixture.mjs'))
    $provider = [Diagnostics.Process]::Start($fixtureStart)
    $providerLine = $provider.StandardOutput.ReadLineAsync()
    if (-not $providerLine.Wait(10000) -or $providerLine.Result -notmatch '^http://127\.0\.0\.1:\d+$') { throw 'Provider fixture did not start.' }
    $providerUrl = $providerLine.Result
    $configuration = @{ model = 'wi007/fixture'; providers = @{ wi007 = @{
        name = 'WI007 loopback fixture'; package = '@opencode/ai/providers/openai-compatible'
        settings = @{ baseURL = "$providerUrl/v1"; apiKey = 'fixture-only'; encoding = 'none' }
        models = @{ fixture = @{ capabilities = @{ tools = $true }; limit = @{ context = 32000; output = 1000 } } }
    } } }
    $configuration | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $scratch 'config/opencode/opencode.json')
    foreach ($entry in $isolated.GetEnumerator()) { $start.Environment[$entry.Key] = $entry.Value }
    foreach ($argument in @('serve', '--hostname', '127.0.0.1', '--port', '0')) {
        $start.ArgumentList.Add($argument)
    }
    $server = [Diagnostics.Process]::Start($start)
    $stderr = $server.StandardError.ReadToEndAsync()
    $line = $server.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(30000) -or $line.Result -notmatch '^server listening on (http://127\.0\.0\.1:\d+)$') {
        throw 'Server did not announce its loopback URL within 30 seconds.'
    }
    $baseUrl = $Matches[1]
    $startupStatuses = [Collections.Generic.List[int]]::new()
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        $ready = Invoke-Probe "$baseUrl/api/info" $authorization
        if ($ready.status) { $startupStatuses.Add($ready.status) }
        if ($ready.status -eq 200) { break }
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Server did not become ready within 30 seconds.' }
        Start-Sleep -Milliseconds 100
    } while ($true)
    $info = $ready.body | ConvertFrom-Json
    if ($info.version -ne '2.1.4' -or $info.pid -ne $server.Id) { throw 'Runtime identity mismatch.' }
    if ([IO.Path]::GetFullPath($info.paths.tmp).TrimEnd('\') -ne (Join-Path $scratch 'tmp/opencode').Replace('/', '\')) {
        throw 'Server temporary path escaped the isolated root.'
    }
    function Check([string] $Name, [string] $Path, [int] $Status = 200, [string] $Method = 'GET', [object] $Payload = $null, [string] $Auth = $authorization) {
        $result = Invoke-Probe "$baseUrl$Path" $Auth 15000 $Method $Payload
        if ($result.status -ne $Status) { throw "$Name expected HTTP $Status, got HTTP $($result.status). Response body omitted." }
        $cases[$Name] = $result
        if ($result.body) { return $result.body | ConvertFrom-Json -AsHashtable }
    }
    if (-not ('Wi007Events' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'task-events-fixture.cs') }
    $events = [Wi007Events]::new("$baseUrl/api/event", $authorization)
    for ($attempt=0; $attempt -lt 100 -and -not $events.Connected; $attempt++) { Start-Sleep -Milliseconds 20 }
    if (-not $events.Connected) { throw 'Event stream unavailable.' }
    $created = Check 'create' '/api/session' 200 'POST' @{location=@{directory=$start.WorkingDirectory};title='Inbox fixture'}
    $id = $created.data.id
    $session = "/api/session/$id"
    $inbox = "$session/inbox"
    $null = Check 'model' "$session/model" 204 'POST' @{model=@{id='fixture';providerID='wi007'}}
    $file = Join-Path $start.WorkingDirectory 'sample.txt'
    [IO.File]::WriteAllText($file, 'Fixture')
    $files = @(@{uri=([uri]$file).AbsoluteUri;name='sample.txt'},@{uri='data:text/plain;base64,SGk=';name='inline.txt'})
    $first = 'msg_wi020_files'
    $second = 'msg_wi020_task'
    $text = "Review these notes`n第二行"
    $admitted = Check 'parkSteer' "$session/prompt" 200 'POST' @{id=$first;text=$text;files=$files;delivery='steer';resume=$false}
    $null = Check 'parkQueue' "$session/prompt" 200 'POST' @{id=$second;text='WI007:stall';delivery='queue';resume=$false}
    $initial = Check 'parked' $inbox
    if ($admitted.data.id -ne $first -or $admitted.data.sessionID -ne $id -or $initial.data[0].delivery -ne 'steer' -or
        $initial.data[1].id -ne $second -or $initial.data[1].delivery -ne 'queue') { throw 'Unexpected parked input.' }
    $null = Check 'textOnly' "$inbox/$first" 400 'PATCH' @{text='Must not replace'}
    $null = Check 'invalidDelivery' "$inbox/$first" 400 'PATCH' @{delivery='later'}
    $null = Check 'enqueue' "$inbox/$first" 204 'PATCH' @{delivery='queue'}
    $updated = Check 'afterEnqueue' $inbox
    $item = $updated.data[0]
    if ($item.id -ne $first -or $item.sessionID -ne $id -or $item.delivery -ne 'queue' -or $item.payload.text -cne $text -or
        $item.time.created -ne $admitted.data.time.created -or $item.payload.files.Count -ne 2 -or
        $item.payload.files[0].source.type -ne 'uri' -or $item.payload.files[1].source.type -ne 'inline') { throw 'Changed parked payload.' }
    $null = Check 'sameDelivery' "$inbox/$first" 409 'PATCH' @{delivery='queue'}
    $null = Check 'parkText' "$session/prompt" 200 'POST' @{id='msg_wi020_text';text='Original';delivery='steer';resume=$false}
    $null = Check 'patchWithText' "$inbox/msg_wi020_text" 204 'PATCH' @{delivery='queue';text='Must not replace'}
    $unchanged = (Check 'afterText' $inbox).data[2]
    if ($unchanged.payload.text -cne 'Original' -or $unchanged.delivery -ne 'queue') { throw 'Unexpected text or delivery.' }
    $null = Check 'cancelText' "$inbox/msg_wi020_text" 204 'DELETE'
    $null = Check 'parkMetadata' "$session/prompt" 200 'POST' @{id='msg_wi020_extra';text='Read-only';metadata=@{kind='fixture'};delivery='queue';resume=$false}
    $extra = (Check 'withMetadata' $inbox).data[2]
    if ($extra.id -ne 'msg_wi020_extra' -or $extra.payload.metadata.kind -ne 'fixture') { throw 'Expected a richer payload.' }
    $null = Check 'removeMetadataFixture' "$inbox/msg_wi020_extra" 204 'DELETE'
    $null = Check 'missingUpdate' "$inbox/msg_unknown" 409 'PATCH' @{delivery='queue'}
    $null = Check 'missingCancel' "$inbox/msg_unknown" 204 'DELETE'
    $null = Check 'steer' "$inbox/$second" 204 'PATCH' @{delivery='steer'}
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 200
        $active = Check 'running' '/api/session/active'
        $history = Check 'delivered' "$session/message?limit=50&order=asc"
        if ($active.data.Contains($id) -and $history.data.id -contains $second) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Steering did not start execution.' }
    } while ($true)
    $remaining = Check 'remaining' $inbox
    if ($remaining.data.Count -ne 1 -or $remaining.data[0].id -ne $first) { throw 'Unexpected inbox after steering.' }
    $null = Check 'lateUpdate' "$inbox/$second" 409 'PATCH' @{delivery='queue'}
    $null = Check 'lateCancel' "$inbox/$second" 204 'DELETE'
    $third = 'msg_wi020_cancel'
    $null = Check 'parkDuringExecution' "$session/prompt" 200 'POST' @{id=$third;text='Pending';delivery='queue';resume=$false}
    if ((Check 'beforeCancel' $inbox).data.id -notcontains $third) { throw 'Missing pending item.' }
    $null = Check 'cancel' "$inbox/$third" 204 'DELETE'
    $null = Check 'repeatCancel' "$inbox/$third" 204 'DELETE'
    $after = Check 'afterCancel' $inbox
    $history = Check 'historyAfterCancel' "$session/message?limit=50&order=asc"
    if ($after.data.id -contains $third -or $history.data.id -contains $third -or $history.data.id -notcontains $second -or
        -not (Check 'activeAfterCancel' '/api/session/active').data.Contains($id)) { throw 'Cancellation affected running task.' }
    $null = Check 'interruptFixture' "$session/interrupt?resume=false" 200 'POST'
    $null = Check 'missingSession' '/api/session/ses_missing/inbox' 404
    Start-Sleep -Milliseconds 200
    $events.Dispose()
    $eventData = @($events.Lines.ToArray() | Where-Object { $_.StartsWith('data: ') } |
        ForEach-Object { $_.Substring(6) | ConvertFrom-Json -AsHashtable } | Where-Object type -like 'session.inbox.*')
    $events = $null
    foreach ($type in @('session.inbox.enqueued','session.inbox.delivery.changed','session.inbox.cancelled','session.inbox.delivered')) {
        if (-not @($eventData | Where-Object type -eq $type).Count) { throw "Missing inbox event: $type" }
    }
    foreach ($event in $eventData) {
        if ($event.data.sessionID -ne $id -or $event.data.inboxID -notlike 'msg_wi020_*') { throw 'Unexpected event identity.' }
    }
    $contract = Check 'runtimeContract' '/openapi.json'
    $paths = @('/api/session/{sessionID}/inbox','/api/session/{sessionID}/inbox/{inboxID}')
    $slice = [ordered]@{ openapi = $contract.openapi; info = $contract.info; paths = [ordered]@{}; components = @{ schemas = [ordered]@{} } }
    foreach ($path in $paths) { $slice.paths[$path] = $contract.paths[$path] }
    do {
        $added = $false
        foreach ($match in [regex]::Matches(($slice | ConvertTo-Json -Depth 100), '#/components/schemas/([^"\s]+)')) {
            $key = $match.Groups[1].Value
            if (-not $slice.components.schemas.Contains($key)) { $slice.components.schemas[$key] = $contract.components.schemas[$key]; $added = $true }
        }
    } while ($added)
    $snapshot = Join-Path $PSScriptRoot 'contracts/opencode-2.1.4-inbox.openapi.json'
    if (Test-Path $snapshot) {
        if (-not [Text.Json.Nodes.JsonNode]::DeepEquals([Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($snapshot)), [Text.Json.Nodes.JsonNode]::Parse(($slice | ConvertTo-Json -Depth 100)))) { throw 'Inbox contract changed.' }
    }
    $slice | ConvertTo-Json -Depth 100 | Set-Content (Join-Path $output 'inbox.openapi.json') -Encoding utf8NoBOM
    $cases.Remove('runtimeContract')
    foreach ($name in @($cases.Keys)) {
        if ($cases[$name].body) {
            $cases[$name].body = $cases[$name].body | ConvertFrom-Json -AsHashtable
            if ($cases[$name].body.cursor) {
                foreach ($key in @('next','previous')) {
                    if ($cases[$name].body.cursor[$key]) { $cases[$name].body.cursor[$key] = '<opaque-cursor>' }
                }
            }
        }
    }
    $evidence = @{ version = $info.version; executableSha256 = $expectedHash; cases = $cases; events = $eventData; unobserved = @('Atomic delivery during the HTTP write, synthetic/compaction/move edits','Remote host and POSIX runtime') }
    $json = ($evidence | ConvertTo-Json -Depth 100).Replace(($scratch | ConvertTo-Json -Compress).Trim('"'), '<isolated-root>').Replace($scratch, '<isolated-root>')
    $json = $json.Replace(([Uri]$scratch).AbsoluteUri, 'file:///<isolated-root>')
    if ($json.Contains($password) -or $json.Contains($authorization)) { throw 'Credential in evidence.' }
    [IO.File]::WriteAllText((Join-Path $output 'inbox-evidence.json'),$json+"`n")
    Write-Output "Inbox probes passed; evidence saved to $output"
}
finally {
    if ($events) { $events.Dispose() }
    if ($provider) { if (-not $provider.HasExited) { $provider.Kill($true); $provider.WaitForExit() }; $provider.Dispose() }
    if ($server) {
        if (-not $server.HasExited) { $server.Kill($true); $server.WaitForExit() }
        $server.Dispose()
    }
    $client.Dispose(); $handler.Dispose()
    $resolvedScratch = [IO.Path]::GetFullPath($scratch)
    if (-not $resolvedScratch.StartsWith($tempParent.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolvedScratch) -notmatch '^ocd-wi020-[0-9a-f]{32}$') { throw 'Unexpected cleanup path.' }
    for ($retry = 0; ; $retry++) {
        try { Remove-Item -LiteralPath $resolvedScratch -Recurse -Force; break }
        catch { if ($retry -ge 20) { throw }; Start-Sleep -Milliseconds 100 }
    }
}
