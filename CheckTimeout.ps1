# Run with Windows PowerShell after Build.ps1. No game, network, or wall-clock wait is required.
param([string]$MultiplayerDll, [string]$GameDir = $env:CSII_INSTALLATIONPATH)
$ErrorActionPreference = 'Stop'
if (!$MultiplayerDll) {
    $cache = "$env:USERPROFILE\AppData\LocalLow\Colossal Order\Cities Skylines II\.cache\mods\pdx_mods"
    $MultiplayerDll = (Get-Item "$cache\150432_17\CS2MultiplayerMod.dll").FullName
}
$out = Join-Path $PSScriptRoot 'dist\BackgroundAutosave'
if (!$GameDir) { $GameDir = (Get-AppxPackage '*CitiesSkylinesII*' | Select-Object -First 1).InstallLocation }
$null = [Reflection.Assembly]::LoadFrom("$GameDir\Cities2_Data\Managed\UnityEngine.CoreModule.dll")
$null = [Reflection.Assembly]::LoadFrom("$out\0Harmony.dll")
$mod = [Reflection.Assembly]::LoadFrom("$out\BackgroundAutosave.dll")
$mp = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($MultiplayerDll))
$harmony = [HarmonyLib.Harmony]::new('backgroundautosave.timeout-test')
$session = [CS2MultiplayerMod.Core.Session.MultiplayerSession]::new($null, $null)
$id = [CS2MultiplayerMod.Core.Networking.ConnectionId]::Server
$peer = [CS2MultiplayerMod.Core.Session.Peer]::new($id)
$flags = [Reflection.BindingFlags]'NonPublic,Instance'
$type = $session.GetType()
$transport = [CS2MultiplayerMod.Core.Networking.Tcp.TcpClientTransport]::new($null)
$type.GetField('_transport', $flags).SetValue($session, $transport)
$type.GetField('_peers', $flags).GetValue($session).Add($id.Value, $peer)
$reasons = $type.GetField('_localCloseReasons', $flags).GetValue($session)
$reap = $type.GetMethod('ReapTimedOutPeers', $flags)
function Check-Silence([long]$now, [bool]$expectDisconnect) {
    $reasons.Clear()
    $null = $reap.Invoke($session, @($now))
    if ($reasons.ContainsKey($id.Value) -ne $expectDisconnect) { throw "Unexpected timeout decision at ${now}ms." }
}
$peer.Handshaked = $true
Check-Silence 10001 $true
try {
    $install = $mod.GetType('BackgroundAutosave.PeerTimeout').GetMethod('Install', [Reflection.BindingFlags]'NonPublic,Static')
    if (!$install.Invoke($null, @($harmony, $mp))) { throw 'Unsupported multiplayer binary.' }
    Check-Silence 20000 $false
    $heartbeat = [CS2MultiplayerMod.Core.Protocol.Messages.Heartbeat]::new()
    $payload = $type.GetField('_codec', $flags).GetValue($session).Encode($heartbeat)
    $null = $type.GetMethod('OnTransportData', $flags).Invoke($session, @($id, $payload, [long]20000))
    if ($peer.LastSeenUnixMs -ne 20000) { throw 'Peer failed to resume on the same connection.' }
    Check-Silence 50000 $false
    Check-Silence 50001 $true
    $null = $type.GetField('_worldLoadingPeers', $flags).GetValue($session).Add($id.Value)
    $peer.GetType().GetField('SlowLoadNoticedForSeenMs', $flags).SetValue($peer, [long]20000)
    Check-Silence 200000 $false
    Check-Silence 200001 $true
    $peer.Handshaked = $false
    Check-Silence 10001 $true
    'PASS: recovered from 20 s silence, expired after 30 s, allowed 180 s for world loading and 10 s for handshake.'
} finally {
    $harmony.UnpatchAll($harmony.Id)
    $transport.Dispose()
}
