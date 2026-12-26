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
$scratch = Join-Path $tempParent ('ocd-wi021-' + [Guid]::NewGuid().ToString('N'))
if ($output.StartsWith($scratch, [StringComparison]::OrdinalIgnoreCase)) { throw 'Output must be outside scratch storage.' }
New-Item -ItemType Directory $scratch | Out-Null
$server = $null
$cases = [ordered]@{}
$checks = [ordered]@{}
$states = [ordered]@{}
$provider = $null
$events = $null
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(45)
$password = [Guid]::NewGuid().ToString('N')
$authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("opencode:$password"))

function Invoke-Probe([string] $Url, [string] $Authorization, [int] $TimeoutMs = 45000, [string] $Method = 'GET', [object] $Payload = $null) {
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
    foreach ($entry in $isolated.GetEnumerator()) { $start.Environment[$entry.Key] = $entry.Value }
    foreach ($argument in @('serve', '--hostname', '127.0.0.1', '--port', '0')) {
        $start.ArgumentList.Add($argument)
    }
    $fixtureStart = [Diagnostics.ProcessStartInfo]::new('node')
    $fixtureStart.UseShellExecute = $false
    $fixtureStart.CreateNoWindow = $true
    $fixtureStart.RedirectStandardOutput = $true
    $fixtureStart.ArgumentList.Add((Join-Path $PSScriptRoot 'review-provider-fixture.mjs'))
    $fixtureStart.Environment['WI016_FIXTURE_ROOT'] = Join-Path $scratch 'project 测试 #pct%'
    $provider = [Diagnostics.Process]::Start($fixtureStart)
    $providerLine = $provider.StandardOutput.ReadLineAsync()
    if(-not $providerLine.Wait(10000) -or $providerLine.Result -notmatch '^http://127\.0\.0\.1:\d+$') { throw 'Review provider failed to start.' }
    $providerUrl = $providerLine.Result
    @{ model='wi016/fixture'; providers=@{wi016=@{name='WI016 fixture';package='@opencode/ai/providers/openai-compatible';settings=@{baseURL="$providerUrl/v1";apiKey='fixture-only';encoding='none'};models=@{fixture=@{capabilities=@{tools=$true};limit=@{context=32000;output=1000}}}}}} | ConvertTo-Json -Depth 20 | Set-Content (Join-Path $scratch 'config/opencode/opencode.json')
    function Start-FixtureServer {
        $script:server = [Diagnostics.Process]::Start($start)
        $stderr = $server.StandardError.ReadToEndAsync()
        $line = $server.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(30000) -or $line.Result -notmatch '^server listening on (http://127\.0\.0\.1:\d+)$') {
            throw 'Server did not announce its loopback URL within 30 seconds.'
        }
        $script:baseUrl = $Matches[1]
        $startupStatuses = [Collections.Generic.List[int]]::new()
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        do {
            $ready = Invoke-Probe "$baseUrl/api/info" $authorization
            if ($ready.status) { $startupStatuses.Add($ready.status) }
            if ($ready.status -eq 200) { break }
            if ([DateTime]::UtcNow -ge $deadline) { throw 'Server did not become ready within 30 seconds.' }
            Start-Sleep -Milliseconds 100
        } while ($true)
        $script:info = $ready.body | ConvertFrom-Json
        if ($info.version -ne '2.1.4' -or $info.pid -ne $server.Id) { throw 'Runtime identity mismatch.' }
        if ([IO.Path]::GetFullPath($info.paths.tmp).TrimEnd('\') -ne (Join-Path $scratch 'tmp/opencode').Replace('/', '\')) {
            throw 'Server temporary path escaped the isolated root.'
        }
    }
    Start-FixtureServer
    function Check([string] $Name, [string] $Path, [int] $Status = 200, [string] $Method = 'GET', [object] $Payload = $null, [string] $Auth = $authorization) {
        $result = Invoke-Probe "$baseUrl$Path" $Auth 45000 $Method $Payload
        if ($result.status -ne $Status) { throw "$Name expected HTTP $Status, got HTTP $($result.status). Response body omitted." }
        $cases[$Name] = $result.status
        if ($result.body) { return $result.body | ConvertFrom-Json -AsHashtable }
    }
    $projectA = $fixtureStart.Environment['WI016_FIXTURE_ROOT']
    New-Item -ItemType Directory $projectA | Out-Null
    function FixtureGit([string[]] $Arguments) {
        & git -C $projectA @Arguments | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Fixture git command failed.' }
    }
    FixtureGit @('init','-b','main')
    FixtureGit @('config','user.email','fixture@example.invalid')
    FixtureGit @('config','user.name','Fixture')
    FixtureGit @('config','core.autocrlf','false')
    $file = Join-Path $projectA 'modified.txt'
    $other = Join-Path $projectA 'other.txt'
    [IO.File]::WriteAllText($file,"baseline`n")
    [IO.File]::WriteAllText($other,"unrelated`n")
    FixtureGit @('add','.')
    FixtureGit @('commit','-m','baseline')
    $created = Check 'create' '/api/session' 200 'POST' @{location=@{directory=$projectA};title='Release notes'}
    $id = $created.data.id
    $session = "/api/session/$id"
    $null = Check 'allowWrite' $session 204 'PATCH' @{permissions=@(@{action='write';resource='*';effect='allow'},@{action='edit';resource='*';effect='allow'})}
    $null = Check 'selectModel' "$session/model" 204 'POST' @{model=@{id='fixture';providerID='wi016'}}
    $baselineHash = (Get-FileHash -LiteralPath $file).Hash
    $turnHashes = @{}
    $null = Check 'selectAgent' "$session/agent" 204 'POST' @{agent='build'}
    if (-not ('Wi007Events' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'task-events-fixture.cs') }
    $events = [Wi007Events]::new("$baseUrl/api/event", $authorization)
    for ($retry=0; $retry -lt 150 -and -not $events.Connected; $retry++) { Start-Sleep -Milliseconds 20 }
    if (-not $events.Connected) { throw 'Missing event subscription.' }
    foreach ($i in 1..3) {
        $null = Check "prompt$i" "$session/prompt" 200 'POST' @{id="msg_wi021_turn$i";text="Review release $i"}
        $null = Check "wait$i" "/api/experimental/session/$id/wait" 204 'POST'
        $turnHashes[$i] = (Get-FileHash -LiteralPath $file).Hash
        if ([IO.File]::ReadAllText($file).Trim() -ne "controlled turn $i") { throw "Expected turn $i" }
    }

    function Assert-Fixture([string] $Name, [bool] $Condition) {
        if (-not $Condition) { throw "Unexpected result for $Name" }
        $checks[$Name] = $true
    }
    function Get-FixtureState([string] $Key, [string] $Owner = $id) {
        $url = "/api/session/$Owner"
        $metadata = (Check "$Key.metadata" $url).data
        $records = (Check "$Key.history" "$url/message?limit=100&order=asc").data
        $queue = (Check "$Key.inbox" "$url/inbox").data
        if ($metadata.id -ne $Owner -or $metadata.location.directory -ne $projectA -or $metadata.projectID -ne $created.data.projectID) {
            throw 'Owner mismatch.'
        }
        $state = [ordered]@{
            owner = $Owner
            fork = $metadata.fork
            stage = $metadata.revert
            messages = @($records | ForEach-Object { $_.id })
            inputs = @($records | Where-Object type -eq user | ForEach-Object { $_.text })
            queue = @($queue | ForEach-Object { $_.id })
            fileSha256 = (Get-FileHash -LiteralPath $file).Hash
            unrelatedSha256 = (Get-FileHash -LiteralPath $other).Hash
        }
        $states[$Key] = $state
        return $state
    }
    function Set-FixtureStage([string] $Key, [string] $Target, [bool] $Files = $true) {
        $staged = (Check $Key "$session/revert/stage" 200 POST @{messageID=$Target;files=$Files}).data
        $state = Get-FixtureState $Key
        Assert-Fixture "$Key identity" ($staged.messageID -eq $Target -and $state.stage.messageID -eq $Target -and
            $state.stage.snapshot -eq $staged.snapshot -and ($state.stage.files | ConvertTo-Json -Depth 15 -Compress) -ceq ($staged.files | ConvertTo-Json -Depth 15 -Compress))
        return $state
    }
    function Clear-FixtureStage([string] $Key) {
        $null = Check $Key "$session/revert" 204 DELETE
        $state = Get-FixtureState $Key
        Assert-Fixture "$Key no stage" ($null -eq $state.stage)
        return $state
    }

    $original = Get-FixtureState 'original'
    $rows = (Check 'boundaries' "$session/message?limit=100&order=asc").data
    $types = @($rows | ForEach-Object { $_.type })
    $cases['recordedTypes'] = $types
    $first = 'msg_wi021_turn1'
    $second = 'msg_wi021_turn2'
    $third = 'msg_wi021_turn3'
    $secondIndex = [array]::IndexOf($original.messages, $second)
    $range = (Check 'turnRange' "$session/diff?from=$second&to=$third&context=3").data
    Assert-Fixture 'known snapshot range' ($secondIndex -gt 0 -and $range.Count -eq 1 -and $range[0].file -eq 'modified.txt' -and
        $range[0].patch.Contains('-controlled turn 1') -and $range[0].patch.Contains('+controlled turn 3'))
    $cases['range'] = $range
    $null = Check 'missingFork' "$session/fork" 404 POST @{before='msg_missing'}
    $null = Check 'missingStage' "$session/revert/stage" 404 POST @{messageID='msg_missing';files=$false}
    $null = Check 'missingOwner' '/api/session/ses_wi021_missing/revert/commit' 404 POST
    $null = Check 'invalidStage' "$session/revert/stage" 400 POST @{}
    $null = Check 'queueBeforeFork' "$session/prompt" 200 POST @{id='msg_wi021_queued';text='Pending';delivery='queue';resume=$false}
    $forks = @{}
    foreach ($kind in @('model-switched','agent-switched','user','assistant','idle','full','repeat')) {
        $index = if ($kind -eq 'full') { $rows.Count } elseif ($kind -in @('user','repeat')) { $secondIndex } else { [array]::IndexOf($types, $kind) }
        if ($index -lt 0) { throw "Missing boundary $kind" }
        $target = if ($index -lt $rows.Count) { $rows[$index].id } else { $rows[-1].id }
        $type = if ($kind -eq 'full') { 'through' } else { 'before' }
        $payload = if ($type -eq 'through') { @{} } else { @{before=$target} }
        $child = (Check "fork.$kind" "$session/fork" 200 POST $payload).data
        $copy = Get-FixtureState "fork.$kind" $child.id
        $forks[$kind] = $copy.owner
        $history = (Check "fork.$kind.content" "/api/session/$($child.id)/message?limit=100&order=asc").data
        $same = $history.Count -eq $index
        for ($j = 0; $j -lt $index; $j++) {
            $same = $same -and $rows[$j].type -eq $history[$j].type -and $rows[$j].text -ceq $history[$j].text -and $rows[$j].id -ne $history[$j].id
        }
        Assert-Fixture "copy $kind" ($same -and $child.id -ne $id -and $child.fork.sessionID -eq $id -and
            $child.fork.boundary.type -eq $type -and $copy.fork.boundary.messageID -eq $target -and $copy.fork.sessionID -eq $id -and
            $copy.fileSha256 -eq $original.fileSha256 -and !$copy.stage -and !$copy.queue.Count)
    }
    $afterFork = Get-FixtureState 'sourceAfterFork'
    Assert-Fixture 'distinct forks, intact source' ($forks.user -ne $forks.repeat -and ($afterFork.messages -join ',') -ceq ($original.messages -join ',') -and $afterFork.queue[0] -eq 'msg_wi021_queued')
    $null = Set-FixtureStage 'parkedStage' $second $false
    $null = Check 'unpark' "$session/inbox/msg_wi021_queued" 204 DELETE
    $noQueue = Get-FixtureState 'unpark'
    Assert-Fixture 'cancellation does not commit' (!$noQueue.queue.Count -and $noQueue.stage.messageID -eq $second)
    $null = Clear-FixtureStage 'clearParkedStage'
    $beforeHistoryOnly = Get-FixtureState 'beforeHistoryOnly'
    $noFiles = Set-FixtureStage 'stageHistoryOnly' $second $false
    Assert-Fixture 'history stage includes no file writes' (!$noFiles.stage.files.Count -and $noFiles.fileSha256 -eq $original.fileSha256 -and
        ($noFiles.messages -join ',') -ceq ($beforeHistoryOnly.messages -join ','))
    $cleared = Clear-FixtureStage 'clearHistoryOnly'
    Assert-Fixture 'clear keeps turns and records idle' (($cleared.inputs -join ',') -ceq ($original.inputs -join ',') -and
        $cleared.messages.Count -eq $beforeHistoryOnly.messages.Count + 1 -and $cleared.fileSha256 -eq $original.fileSha256)
    $null = Clear-FixtureStage 'repeatClear'
    $null = Set-FixtureStage 'historyOnlyBeforeEdit' $second $false
    [IO.File]::WriteAllText($file, 'External edit while history is staged')
    $edit = Get-FixtureState 'editDuringHistoryOnly'
    $afterEdit = Clear-FixtureStage 'clearHistoryAfterEdit'
    Assert-Fixture 'clearing a history-only stage preserves later edits' ($edit.fileSha256 -eq $afterEdit.fileSha256 -and
        $afterEdit.unrelatedSha256 -eq $original.unrelatedSha256)
    [IO.File]::WriteAllText($file, "controlled turn 3`n")
    $null = Check 'defaultStage' "$session/revert/stage" 200 POST @{messageID=$second}
    $default = Get-FixtureState 'defaultStage'
    Assert-Fixture 'default stage immediately changes files' ($default.fileSha256 -eq $turnHashes[1] -and $default.stage.files[0].file -eq 'modified.txt')
    $repeat = Set-FixtureStage 'repeatStage' $second
    $moved = Set-FixtureStage 'moveStage' $third
    Assert-Fixture 'repeat and move use the original snapshot' ($default.stage.snapshot -and $repeat.stage.snapshot -eq $default.stage.snapshot -and
        $moved.stage.snapshot -eq $default.stage.snapshot -and $moved.fileSha256 -eq $turnHashes[2])
    $reset = Clear-FixtureStage 'clearMoved'
    Assert-Fixture 'clear restores original' ($reset.fileSha256 -eq $original.fileSha256)
    $null = Set-FixtureStage 'beforeSwitchingMode' $second
    $switched = Set-FixtureStage 'changeToHistoryOnly' $third $false
    Assert-Fixture 'switching to history only can rewrite files' ($switched.fileSha256 -eq $original.fileSha256)
    $null = Clear-FixtureStage 'clearSwitched'
    foreach ($kind in @('assistant','idle','model-switched')) {
        $target = ($rows | Where-Object type -eq $kind | Select-Object -First 1).id
        $null = Set-FixtureStage "rawStage.$kind" $target $false
        $null = Clear-FixtureStage "rawClear.$kind"
    }

    [IO.File]::WriteAllText($file, 'Edited before staging')
    [IO.File]::WriteAllText($other, 'Unrelated edit before staging')
    $dirty = Get-FixtureState 'dirty'
    $applied = Set-FixtureStage 'dirtyStage' $second
    Assert-Fixture 'stage overwrites an edited target' ($applied.fileSha256 -eq $turnHashes[1] -and $applied.unrelatedSha256 -eq $dirty.unrelatedSha256)
    [IO.File]::WriteAllText($file, 'Edited after staging')
    [IO.File]::WriteAllText($other, 'Unrelated edit after staging')
    $external = Get-FixtureState 'external'
    $cleared = Clear-FixtureStage 'dirtyClear'
    Assert-Fixture 'clear overwrites new target edits only' ($cleared.fileSha256 -eq $dirty.fileSha256 -and $cleared.unrelatedSha256 -eq $external.unrelatedSha256)
    [IO.File]::WriteAllText($file, "controlled turn 3`n")
    FixtureGit @('add','.')
    FixtureGit @('commit','-m','third turn')
    $clean = Get-FixtureState 'clean'
    Assert-Fixture 'clean repository' (!(& git -C $projectA status --porcelain=v1))
    $staged = Set-FixtureStage 'cleanStage' $first
    Assert-Fixture 'clean first turn restores baseline' ($staged.fileSha256 -eq $baselineHash -and $staged.unrelatedSha256 -eq $clean.unrelatedSha256)
    $null = Clear-FixtureStage 'cleanClear'
    $staged = Set-FixtureStage 'beforeRestart' $second
    Start-Sleep -Milliseconds 200
    $events.Dispose()
    $eventTypes = @($events.Lines.ToArray() | Where-Object { $_.StartsWith('data: ') } |
        ForEach-Object { ($_.Substring(6) | ConvertFrom-Json -AsHashtable).type } | Where-Object { $_ -match 'revert|fork' } | Sort-Object -Unique)
    $events = $null
    $server.Kill($true)
    $server.WaitForExit()
    $server.Dispose()
    $server = $null
    Start-FixtureServer
    $events = [Wi007Events]::new("$baseUrl/api/event", $authorization)
    for ($retry=0; $retry -lt 150 -and -not $events.Connected; $retry++) { Start-Sleep -Milliseconds 20 }
    if (-not $events.Connected) { throw 'Missing event subscription after restart.' }
    $restart = Get-FixtureState 'afterRestart'
    Assert-Fixture 'durable identity and patch' ($restart.stage.messageID -eq $second -and $restart.stage.snapshot -eq $staged.stage.snapshot -and
        $restart.stage.files[0].patch -ceq $staged.stage.files[0].patch -and $restart.fileSha256 -eq $turnHashes[1])
    [IO.File]::WriteAllText($file, 'External edit retained on commit')
    $preCommit = Get-FixtureState 'beforeCommit'
    $null = Check 'commit' "$session/revert/commit" 204 POST
    $commit = Get-FixtureState 'commit'
    $expected = $original.messages[0..($secondIndex - 1)] -join ','
    Assert-Fixture 'commit drops target and suffix without writing files' (!$commit.stage -and ($commit.messages -join ',') -ceq $expected -and
        $commit.fileSha256 -eq $preCommit.fileSha256 -and $commit.unrelatedSha256 -eq $clean.unrelatedSha256 -and !$commit.queue.Count)
    $null = Check 'repeatCommit' "$session/revert/commit" 204 POST
    $again = Get-FixtureState 'repeatCommit'
    Assert-Fixture 'commit without stage is a no-op' (($again.messages -join ',') -ceq $expected -and $again.fileSha256 -eq $commit.fileSha256)
    $null = Check 'removedTarget' "$session/revert/stage" 404 POST @{messageID=$second;files=$false}
    $null = Check 'removedFork' "$session/fork" 404 POST @{before=$second}

    # A parked input does not make the server busy. The app must still block revert.
    $id = $forks.full
    $session = "/api/session/$id"
    $null = Check 'park' "$session/prompt" 200 POST @{id='msg_wi021_park';text='Parked';delivery='queue';resume=$false}
    $parked = Get-FixtureState 'parked'
    $target = $parked.messages[$secondIndex]
    $withQueue = Set-FixtureStage 'queuedStage' $target $false
    $null = Check 'queuedCommit' "$session/revert/commit" 204 POST
    $empty = Get-FixtureState 'queuedCommit'
    Assert-Fixture 'commit also removes queued input' ($withQueue.queue[0] -eq 'msg_wi021_park' -and !$empty.queue.Count -and
        !$empty.stage -and $empty.inputs.Count -eq 1 -and $empty.fileSha256 -eq $parked.fileSha256)
    $id = $forks.user
    $session = "/api/session/$id"
    $selected = Get-FixtureState 'beforeImplicit'
    $null = Set-FixtureStage 'implicitStage' $selected.messages[2] $false
    $null = Check 'implicitPrompt' "$session/prompt" 200 POST @{id='msg_wi021_implicit';text='New parked input';delivery='queue';resume=$false}
    $implicit = Get-FixtureState 'implicitCommit'
    Assert-Fixture 'even parked submission commits' (!$implicit.stage -and $implicit.queue[0] -eq 'msg_wi021_implicit' -and
        !$implicit.inputs.Count -and $implicit.fileSha256 -eq $selected.fileSha256)

    $emptySession = (Check 'emptySession' '/api/session' 200 POST @{location=@{directory=$projectA};title='Empty'}).data.id
    $null = Check 'emptyFork' "/api/session/$emptySession/fork" 400 POST @{}
    $null = Check 'busyPermissions' "/api/session/$emptySession" 204 PATCH @{permissions=@(@{action='write';resource='*';effect='ask'},@{action='edit';resource='*';effect='ask'})}
    $null = Check 'busyModel' "/api/session/$emptySession/model" 204 POST @{model=@{id='fixture';providerID='wi016'}}
    $null = Check 'busyPrompt' "/api/session/$emptySession/prompt" 200 POST @{id='msg_wi021_busy';text='Wait for the fixture decision'}
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    while (!(Check 'permission' "/api/session/$emptySession/permission").data.Count) {
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Missing pending permission.' }
        Start-Sleep -Milliseconds 120
    }
    $null = Check 'busyStage' "/api/session/$emptySession/revert/stage" 409 POST @{messageID='msg_wi021_busy';files=$false}
    $null = Check 'busyClear' "/api/session/$emptySession/revert" 409 DELETE
    $null = Check 'busyCommit' "/api/session/$emptySession/revert/commit" 409 POST
    $null = Check 'interruptFixture' "/api/session/$emptySession/interrupt?resume=false" 200 POST
    Start-Sleep -Milliseconds 200
    $events.Dispose()
    $eventTypes += @($events.Lines.ToArray() | Where-Object { $_.StartsWith('data: ') } |
        ForEach-Object { ($_.Substring(6) | ConvertFrom-Json -AsHashtable).type } | Where-Object { $_ -match 'revert|fork' })
    $eventTypes = @($eventTypes | Sort-Object -Unique)
    $events = $null
    foreach ($eventType in @('session.forked','session.revert.staged','session.revert.cleared','session.revert.committed')) {
        Assert-Fixture "received $eventType" ($eventTypes -contains $eventType)
    }
    $contract = Check 'runtimeContract' '/openapi.json'
    $paths = @('/api/session/{sessionID}/fork','/api/session/{sessionID}/revert/stage','/api/session/{sessionID}/revert','/api/session/{sessionID}/revert/commit')
    $slice = [ordered]@{openapi=$contract.openapi;info=$contract.info;paths=[ordered]@{};components=@{schemas=[ordered]@{}}}
    foreach($path in $paths) {$slice.paths[$path]=$contract.paths[$path]}
    do {
        $added=$false
        foreach($match in [regex]::Matches(($slice | ConvertTo-Json -Depth 100),'#/components/schemas/([^"\s]+)')) {
            $key=$match.Groups[1].Value
            if(-not $slice.components.schemas.Contains($key)) {$slice.components.schemas[$key]=$contract.components.schemas[$key];$added=$true}
        }
    } while($added)
    $snapshot = Join-Path $PSScriptRoot 'contracts/opencode-2.1.4-history.openapi.json'
    if(Test-Path $snapshot) {
        if(-not [Text.Json.Nodes.JsonNode]::DeepEquals([Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($snapshot)),[Text.Json.Nodes.JsonNode]::Parse(($slice|ConvertTo-Json -Depth 100)))) {throw 'History contract changed.'}
    }
    $slice | ConvertTo-Json -Depth 100 | Set-Content (Join-Path $output 'history.openapi.json') -Encoding utf8NoBOM
    $cases.Remove('runtimeContract')
    $evidence = [ordered]@{
        version=$info.version; executableSha256=$expectedHash; assertions=$checks; cases=$cases
        events=$eventTypes; states=$states
        unobserved=@('Concurrent changes within the final request', 'Remote and POSIX services', 'Non-text restores')
    }
    $json = $evidence | ConvertTo-Json -Depth 50
    if ($json.Contains($password) -or $json.Contains($authorization) -or $json.Contains('ocd-wi021-') -or $json.Contains('127.0.0.1')) { throw 'Private data in evidence.' }
    $json | Set-Content (Join-Path $output 'history-evidence.json') -Encoding utf8NoBOM
    Write-Output "History probes passed with $($checks.Count) assertions and $($states.Count) snapshots. Evidence saved to $output"
}
finally {
    if ($events) { $events.Dispose() }
    if ($server) {
        if (-not $server.HasExited) { $server.Kill($true); $server.WaitForExit() }
        $server.Dispose()
    }
    if ($provider) { if (-not $provider.HasExited) { $provider.Kill($true); $provider.WaitForExit() }; $provider.Dispose() }
    $client.Dispose(); $handler.Dispose()
    $resolvedScratch = [IO.Path]::GetFullPath($scratch)
    if (-not $resolvedScratch.StartsWith($tempParent.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolvedScratch) -notmatch '^ocd-wi021-[0-9a-f]{32}$') { throw 'Unexpected cleanup path.' }
    for ($retry = 0; ; $retry++) {
        try { Remove-Item -LiteralPath $resolvedScratch -Recurse -Force; break }
        catch { if ($retry -ge 20) { throw }; Start-Sleep -Milliseconds 100 }
    }
}
