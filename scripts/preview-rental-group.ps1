[CmdletBinding()]
param(
    [Parameter(Mandatory)][uri]$BotUrl,
    [Parameter(Mandatory)][guid]$BotId,
    [Parameter(Mandatory)][guid]$GroupId,
    [string]$RentalSnapshotPath
)

$ErrorActionPreference = 'Stop'
if (-not $env:MUNIBOT_REVIEW_TOKEN) { throw 'Configure a private read token in MUNIBOT_REVIEW_TOKEN.' }
if ($BotId -eq [guid]::Empty -or $GroupId -eq [guid]::Empty) { throw 'Supply the bot and group UUIDs.' }
if (($BotUrl.Scheme -ne 'https' -and !($BotUrl.IsLoopback -and $BotUrl.Scheme -eq 'http')) -or
    $BotUrl.UserInfo -or $BotUrl.Query -or $BotUrl.Fragment) { throw 'Use an HTTPS or loopback bot base URL.' }

$request = @{ botId = $BotId.ToString() }
if ($RentalSnapshotPath) {
    $snapshot = Get-Content -LiteralPath $RentalSnapshotPath -Raw | ConvertFrom-Json
    if ($snapshot.groupId -ne $GroupId.ToString() -or !$snapshot.observedAt -or
        $snapshot.activeOrGraceAvatarIds -isnot [array]) { throw 'Invalid rental snapshot for this group.' }
    $request.rentals = @{
        groupId = $GroupId.ToString()
        observedAt = ([DateTimeOffset]$snapshot.observedAt).ToUniversalTime().ToString('o')
        activeOrGraceAvatarIds = @($snapshot.activeOrGraceAvatarIds | ForEach-Object { ([guid]$_).ToString() })
    }
}
$request.expiresAt = [DateTimeOffset]::UtcNow.AddSeconds(25).ToString('o')
$uri = $BotUrl.AbsoluteUri.TrimEnd('/') + "/api/groups/$GroupId/rental-preview"
$headers = @{ 'X-Munibot-Token' = $env:MUNIBOT_REVIEW_TOKEN }
try {
    $result = Invoke-RestMethod -Uri $uri -Method Post -Headers $headers -MaximumRedirection 0 -TimeoutSec 30 `
        -ContentType 'application/json' -Body ($request | ConvertTo-Json -Depth 5)
    if ($result.groupId -ne $GroupId.ToString() -or !$result.returnedCount -or
        $result.members.Count -ne $result.returnedCount) { throw 'Unexpected rental review response.' }
    $result
} finally {
    $headers.Clear()
}
