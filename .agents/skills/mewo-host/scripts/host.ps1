[CmdletBinding(DefaultParameterSetName='Status')]
param(
    [Parameter(ParameterSetName='Status')][switch]$Status,
    [Parameter(Mandatory, ParameterSetName='Logs')][UInt64]$MessageId,
    [Parameter(Mandatory, ParameterSetName='Audit')][ValidatePattern('^[0-9a-fA-F]{16}\z')][string]$OperationId,
    [Parameter(Mandatory, ParameterSetName='Time')][DateTimeOffset]$At,
    [Parameter(Mandatory, ParameterSetName='Deploy')][switch]$Deploy,
    [Parameter(Mandatory, ParameterSetName='Registry')][ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9-]{0,38}\z')][string]$RegistryLogin,
    [switch]$CheckOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../../..").Path

function Read-HostSettings {
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $root 'deploy.ps1'), [ref]$null, [ref]$errors)
    if ($errors.Count) { throw 'config' }
    $settings = @{}
    $assignments = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] }, $true)
    foreach ($node in $assignments) {
        if ($node.Left -isnot [System.Management.Automation.Language.VariableExpressionAst]) { continue }
        $key = $node.Left.VariablePath.UserPath
        if ($key -notin 'SshUser','SshHost','SshPassword','RemoteDir') { continue }
        $value = $node.Right.Expression
        if ($value -isnot [System.Management.Automation.Language.StringConstantExpressionAst]) { throw 'literal' }
        $settings.Add($key, $value.Value)
    }
    if ($settings.Count -ne 4 -or $settings.RemoteDir -notmatch '^/[a-zA-Z0-9_./-]+\z' -or
        $settings.Values -contains '') { throw 'settings' }
    return $settings
}

function Invoke-HostCommand([string]$Command, [int]$Seconds = 120) {
    $result = Invoke-SSHCommand -SessionId $session.SessionId -Command $Command -TimeOut $Seconds -ErrorAction Stop
    if ($null -eq $result -or $result.ExitStatus -ne 0) { throw 'remote' }
    return $result.Output
}

function Set-RegistryLogin([SecureString]$Token) {
    if ($Token.Length -eq 0) { throw 'empty token' }
    $bytes = [Text.Encoding]::UTF8.GetBytes(([pscredential]::new($RegistryLogin, $Token)).GetNetworkCredential().Password)
    $command = $session.Session.CreateCommand("umask 077; docker login ghcr.io --username '$RegistryLogin' --password-stdin")
    try {
        $command.CommandTimeout = [TimeSpan]::FromSeconds(60)
        $pending = $command.ExecuteAsync()
        $inputStream = $command.CreateInputStream()
        try {
            $inputStream.Write($bytes, 0, $bytes.Length)
            $inputStream.WriteByte(10)
        } finally {
            $inputStream.Dispose()
        }
        $pending.GetAwaiter().GetResult()
        if ($command.ExitStatus -ne 0) { throw 'registry login rejected' }
        'GHCR login OK.'
    } finally {
        [array]::Clear($bytes)
        $command.Dispose()
    }
}

function Get-BotStatus {
    $probe = @'
set -e
git rev-parse HEAD
id=$(docker compose ps -aq mewo-bot)
test -n "$id"
docker inspect -f '{{.State.Status}} {{.RestartCount}} {{.Image}} {{.State.OOMKilled}}' "$id"
docker image inspect -f '{{.Id}}' "$(docker inspect -f '{{.Config.Image}}' "$id")"
docker logs --since "$(docker inspect -f '{{.State.StartedAt}}' "$id")" --tail 500 "$id" 2>&1 | grep -icE 'Gateway.*Ready|Gateway.*Connected|Discord.*Ready' || :
df -Pm . | awk 'END{print $4}'
awk '/^MemAvailable:/{print int($2/1024)}' /proc/meminfo
docker inspect -f '{{.State.Status}}' cliproxy 2>/dev/null || echo unknown
pgrep -fc '^docker compose up .*--build .*mewo-bot|^sh scripts/deploy-image.sh ' || :
docker logs --since "$(docker inspect -f '{{.State.StartedAt}}' "$id")" --tail 5000 "$id" 2>&1 | awk '
/Не удалось проверить доступ к участникам Discord|members_probe_failed/{status="probe_failed"}
/Сводки по нескольким каналам отключены|members_disabled/{status="disabled"}
/members_enabled/{status="enabled"}
/members_incomplete/{status="incomplete"}
/members_recovered/{status="recovered"}
END {print status?status:"unknown"}'
uname -m
docker inspect -f '{{with index .Config.Labels "org.opencontainers.image.revision"}}{{.}}{{else}}unknown{{end}}' "$id"
'@
    $lines = @(Invoke-HostCommand ($prefix + $probe.Replace("`r",'')))
    if ($lines.Count -ne 11 -or $lines[9] -cnotmatch '^[a-zA-Z0-9_]+$' -or $lines[10] -cnotmatch '^(unknown|[a-f0-9]{40})$' -or
        $lines[8] -cnotmatch '^(probe_failed|disabled|incomplete|enabled|recovered|unknown)$' -or $lines[0] -cnotmatch '^[a-f0-9]{40}$' -or
        $lines[2] -cnotmatch '^sha256:[a-f0-9]{64}$' -or $lines[6] -notmatch '^[a-z]+$' -or
        $lines[1] -cnotmatch '^([a-z]+) (\d+) (sha256:[a-f0-9]{64}) (true|false)$') { throw 'status' }
    [pscustomobject]@{
        Commit=$lines[0]; State=$Matches[1]; Restarts=[int]$Matches[2]; Image=$Matches[3]
        ImageMatches=($Matches[3] -eq $lines[2]); OomKilled=($Matches[4] -eq 'true')
        GatewaySignals=[int]$lines[3]; DiskFreeMiB=[int]$lines[4]; MemoryAvailableMiB=[int]$lines[5]; Proxy=$lines[6]
        DeployProcesses=[int]$lines[7]; MembersSignal=$lines[8]
        Architecture=$lines[9]; ImageRevision=$lines[10]
    }
}

function Get-AuditEvents {
    $target = if ($OperationId) { '"operationId":"' + $OperationId.ToLowerInvariant() + '"' } else { '"request":' + $MessageId + ',' }
    $filter = @'
set -o pipefail
docker compose exec -T mewo-bot sh -c 'for f in /app/logs/audit/audit-*.jsonl; do if test -f "$f"; then cat "$f"; fi; done' |
awk -v target='TARGET' '
index($0,target) {
  out=""
  while (match($0,/"operationId":"[0-9a-f]+"|"(stage|code|tool|scope)":"[a-z_]+"|"(continued|authorFilter|dateFilter|oldest|more)":(true|false)|"(elapsedMs|parts|images|count|bytes)":[0-9]+/)) {
    field=substr($0,RSTART,RLENGTH)
    gsub(/"/,"",field)
    out=out " " field
    $0=substr($0,RSTART+RLENGTH)
  }
  print out
}' | tail -200
'@
    foreach ($row in Invoke-HostCommand ($prefix + $filter.Replace("'TARGET'", "'$target'").Replace("`r",''))) {
        if ($row -cmatch '^ operationId:[0-9a-f]{16}( (stage|code|scope|tool):[a-z_]{1,48}| (continued|authorFilter|dateFilter|oldest|more):(true|false)| (elapsedMs|parts|images|count|bytes):[0-9]+)+$') { $row.Trim() }
    }
}

function Get-MessageEvents {
    if ($MessageId) { $At = [DateTimeOffset]::FromUnixTimeMilliseconds(($MessageId -shr 22) + 1420070400000) }
    $at = $At.ToUniversalTime()
    $start = $at.AddSeconds(-10)
    $stop = $at.AddMinutes(12)
    $dates = @($start.ToString('yyyyMMdd'),$stop.ToString('yyyyMMdd')) | Select-Object -Unique
    $events = 'HttpRequestException|WebSocketException|GatewayReconnectException|TaskCanceledException|TimeoutException|HTTP [0-9]{3}|Responses API|Chat Completions|proxy_[a-z_0-9]+|summarize_period|summarize_channels|нет результата|ошибка связи с прокси|истекло время ожидания прокси|промежуточная сводка|итоговая сводка'
    $events += '|RateLimitedException|HttpException|OperationCanceledException|сводка прервана при чтении страницы|прочитано [0-9]+|пропущена часть сводки|пропущено сообщение|[Rr]ate [Ll]imit|InvalidDataException'
    $events += '|Не удалось перевести карточку X|Быстрый запрос|ArgumentException|InvalidOperationException|NullReferenceException|FileNotFoundException|IOException|JsonException|BadRequest|Unauthorized|Invalid Form Body'
    $events += '|Ответ, символов [0-9]+, изображений [0-9]+|изображений [0-9]+|Не удалось скачать медиа|Перевод X|вложения недоступны|ошибка правки'
    $target = if ($MessageId) { "$MessageId" } else { 'NO_MESSAGE_ID' }
    $from = $start.ToString('yyyy-MM-dd HH:mm:ss')
    $to = $stop.ToString('yyyy-MM-dd HH:mm:ss')
    "UTC $from .. $to"
    foreach ($date in $dates) {
        $filter = @'
set -o pipefail
docker compose exec -T mewo-bot sh -c 'test -r "$1" || { echo missing; exit; }; tail -n 50000 "$1"' sh /app/logs/bot-DATE.log |
awk '/^missing$/{print; next}
substr($0,1,19)>="FROM" && substr($0,1,19)<="UNTIL" && /TARGET|WRN|ERR|summarize_period|summarize_channels|Быстрый запрос|Ответ, символов/ {
    tag=index($0,"TARGET") ? "id" : "nearby"
    stamp=substr($0,12,8)
    if(tag=="id") print stamp, tag, "TARGET"
    while(match($0,/EVENTS/)){print stamp,tag,substr($0,RSTART,RLENGTH); $0=substr($0,RSTART+RLENGTH)}
}' | tail -100
'@
        $cmd = $filter.Replace('DATE',$date).Replace('FROM',$from).Replace('UNTIL',$to).Replace('TARGET',$target).Replace('EVENTS',$events)
        foreach ($row in Invoke-HostCommand ($prefix + $cmd.Replace("`r",''))) {
            if ($row -eq 'missing') { "No log for $date" }
            elseif ($row -cmatch "^\d\d:\d\d:\d\d (id|nearby) ($MessageId|$events)$") { $row }
        }
    }
}

$session = $null
$stage = 'local deploy.ps1 / Posh-SSH'
try {
    Import-Module Posh-SSH -ErrorAction Stop
    $cfg = Read-HostSettings
    $prefix = "cd '$($cfg.RemoteDir)' || exit 1; "
    if ($CheckOnly) { 'Local settings OK. No connection.'; return }
    $registryToken = if ($RegistryLogin) { Read-Host 'GHCR token (classic, read:packages)' -AsSecureString }
    $stage = 'SSH connection / trusted host'
    $credential = [pscredential]::new($cfg.SshUser,(ConvertTo-SecureString $cfg.SshPassword -AsPlainText -Force))
    $session = New-SSHSession -ComputerName $cfg.SshHost -Credential $credential -ErrorOnUntrusted -ConnectionTimeout 30 -KeepAliveInterval 15
    if ($RegistryLogin) {
        $stage = 'GHCR login'
        try { Set-RegistryLogin $registryToken } finally { $registryToken.Dispose() }
        return
    }
    if ($PSCmdlet.ParameterSetName -in 'Logs','Audit') {
        $stage = 'audit query'
        Get-AuditEvents
        if ($OperationId) { return }
    }
    if ($PSCmdlet.ParameterSetName -in 'Logs','Time') {
        $stage = 'log query'
        Get-MessageEvents
        return
    }
    if ($Deploy) {
        $stage = 'master / origin/master'
        $expected = git -C $root rev-parse HEAD
        if ($expected -cnotmatch '^[0-9a-f]{40}$' -or $expected -ne (git -C $root rev-parse origin/master) -or
            (Invoke-HostCommand ($prefix + 'git branch --show-current')) -ne 'master') { throw 'branch' }
        $stage = 'check for active deployment'
        if ((Invoke-HostCommand ($prefix + "pgrep -fc '^docker compose up .*--build .*mewo-bot|^sh scripts/deploy-image.sh ' || :")) -ne '0') { throw 'busy' }
        $stage = 'sync master'
        $null = Invoke-HostCommand ($prefix + ('git pull --ff-only && test "$(git rev-parse HEAD)" = {0}' -f $expected))
        $stage = 'deploy (check status before retry)'
        $deploymentClock = [Diagnostics.Stopwatch]::StartNew()
        $timings = @(Invoke-HostCommand ($prefix + "sh scripts/deploy-image.sh '$expected'") 1200)
    }
    $stage = 'status'
    for ($i=0; $i -lt 7; $i++) {
        $state = Get-BotStatus
        if (!$Deploy -or $state.GatewaySignals -gt 0 -or $i -eq 6) { break }
        Start-Sleep -Seconds 5
    }
    if ($Deploy) {
        foreach ($timing in $timings) {
            if ($timing -cmatch '^(PullMs|RecreateMs)=([0-9]+)$') {
                Add-Member -InputObject $state -NotePropertyName $Matches[1] -NotePropertyValue ([long]$Matches[2]) -Force
            }
        }
        Add-Member -InputObject $state -NotePropertyName 'DeployVerifyMs' -NotePropertyValue $deploymentClock.ElapsedMilliseconds
    }
    $state | ConvertTo-Json -Compress
    if ($Deploy -and ($state.Commit -ne $expected -or $state.ImageRevision -ne $expected -or !$state.ImageMatches -or $state.State -ne 'running' -or
        !$state.GatewaySignals -or $state.Restarts -or $state.Proxy -ne 'running')) {
        $stage = 'deployment verification'
        throw 'unverified'
    }
} catch {
    throw "Mewo: $stage failed ($($_.Exception.GetType().Name))."
} finally {
    if ($null -ne $session) { Remove-SSHSession -SessionId $session.SessionId -ErrorAction SilentlyContinue | Out-Null }
}
