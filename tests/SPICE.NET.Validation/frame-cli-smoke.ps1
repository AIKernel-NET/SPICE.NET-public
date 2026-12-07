# Run after a Release build. The three content pins are independent of any replay supplied to the CLI.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$cli = Join-Path $PSScriptRoot '../../src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
$store = Join-Path $PSScriptRoot 'bin/Release/frame-cli-store'
$limit = '65536'

function Invoke-FrameCli([string[]] $CommandLine, $Payload, [string] $ErrorCode) {
    if ($null -eq $Payload) { $raw = dotnet $cli @CommandLine }
    else { $raw = (ConvertTo-Json -InputObject $Payload -Depth 32 -Compress) | dotnet $cli @CommandLine }
    $code = $LASTEXITCODE
    $reply = $raw | ConvertFrom-Json
    if ($reply.command -cne $CommandLine[0] -or $reply.schemaVersion -ne 1) { throw "Invalid envelope: $raw" }
    if ($ErrorCode) {
        if ($code -ne 2 -or $reply.ok -ne $false -or $reply.error -cne $ErrorCode -or
            $reply.PSObject.Properties.Name -contains 'positionKm' -or $reply.PSObject.Properties.Name -contains 'replay') {
            throw "Expected $ErrorCode, received $code $raw"
        }
    }
    elseif ($code -ne 0 -or $reply.ok -ne $true) { throw "Command failed: $code $raw" }
    return $reply
}

$assets = @{
    lsk = @{id='NAIF-LSK';version='naif0012';source='https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls';
        sha256='678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B';validFromUtc='1972-01-01';validThroughUtc='2025-12-31'}
    nutation = @{id='IERS-1996-table-5.1';version='Orekit-13.0-51ff8007';
        source='https://raw.githubusercontent.com/CS-SI/Orekit/51ff800771e25879c30e65d19af05c88f0f90fc4/src/main/resources/assets/org/orekit/IERS-conventions/1996/tab5.1.txt';
        sha256='584C2FD400A65495C49C396B62D6C80199564219E11A72F94B2DB41B1199632C'}
    eop = @{id='IERS-A';version='selected-20261203';source='https://maia.usno.navy.mil/ser7/finals2000A.all';
        sha256='A9DE4D1ABCF20E7A125A5681FB473415046639681C01DEEBFE2703257978B8EC';firstMidnightUtc='2004-04-06';lastMidnightUtc='2004-04-07'}
}
$files = @{lsk='naif0012.tls';nutation='iers-1996-tab5.1.txt';eop='finals2000A-selected.all'}
foreach ($name in $files.Keys) {
    $pin = $assets[$name]
    $path = Join-Path (Join-Path $PSScriptRoot 'Fixtures') $files[$name]
    $null = Invoke-FrameCli @('asset-register',$store,$pin.id,$pin.version,$pin.source,$pin.sha256,$limit,$path,'2026-12-03T00:00:00Z')
}
$convert = @('frame-convert',$store,$limit)
$reproduce = @('frame-replay')
$position = @{x=5102.5096;y=6123.01152;z=6378.1363}
$epoch = @{scale='Utc';nanoseconds=$null;utc=@{date='2004-04-06';hour=7;minute=51;second=28;nanosecond=386000000}}
$request = @{from='J2000';to='Wgs84Ecef';epoch=$epoch;positionKm=$position}
$forward = Invoke-FrameCli $convert @{assets=$assets;request=$request}
$reference = @{x=-1033.47973102366;y=7901.2951932900287;z=6380.356641095992}
foreach ($axis in 'x','y','z') {
    if ([Math]::Abs($forward.positionKm.$axis - $reference[$axis]) -gt 1e-8) { throw "Reference mismatch on $axis" }
}
$saved = $forward.replay
$again = Invoke-FrameCli $reproduce $saved
if ($saved.schemaVersion -ne 3 -or $again.verifiedOriginalOutput -ne $true -or $again.matchesRecordedOutput -ne $true) {
    throw 'New stored frame replay did not verify its output.'
}
foreach ($axis in 'x','y','z') {
    if ($forward.positionKm.$axis -ne $again.positionKm.$axis) { throw "Replay mismatch on $axis" }
}
$withStore = @('frame-replay',$store,$limit)
$checked = Invoke-FrameCli $withStore @{assets=$assets;replay=$saved.evaluation}
if ($checked.verifiedOriginalOutput -ne $true -or $checked.matchesRecordedOutput -ne $true) { throw 'Frame output hash was not verified.' }
$wire = ConvertTo-Json $saved -Depth 32 -Compress
foreach ($stage in 'evaluation','precession','modTod','todTeme','terrestrial') {
    $edited = $wire | ConvertFrom-Json
    $part = if ($stage -eq 'evaluation') { $edited.evaluation } else { $edited.evaluation.$stage }
    $version = if ($stage -eq 'precession') { 3 } else { 2 }
    if ($part.schemaVersion -ne $version -or $part.expectedOutputSha256 -cnotmatch '^[0-9A-F]{64}$') {
        throw "Missing frame hash for $stage."
    }
    $part.expectedOutputSha256 = '0' * 64
    $null = Invoke-FrameCli $reproduce $edited 'ReplayMismatch'
    $part.PSObject.Properties.Remove('expectedOutputSha256')
    $null = Invoke-FrameCli $reproduce $edited 'ReplayMismatch'
}
# Stored schema 2 verified the final XYZ bits. Its evaluation and all stages used their earlier wire schemas.
$legacy = $wire | ConvertFrom-Json
$legacy.schemaVersion = 2
foreach ($part in $legacy.evaluation,$legacy.evaluation.modTod,$legacy.evaluation.todTeme,$legacy.evaluation.terrestrial) {
    $part.PSObject.Properties.Remove('schemaVersion')
    $part.PSObject.Properties.Remove('expectedOutputSha256')
}
$legacy.evaluation.precession.schemaVersion = 2
$legacy.evaluation.precession.PSObject.Properties.Remove('expectedOutputSha256')
$oldStored = Invoke-FrameCli $reproduce $legacy
if ($oldStored.verifiedOriginalOutput -ne $true -or $oldStored.matchesRecordedOutput -ne $true) { throw 'Stored schema 2 lost its XYZ verification.' }
$oldCore = Invoke-FrameCli $withStore @{assets=$assets;replay=$legacy.evaluation}
if ($oldCore.verifiedOriginalOutput -ne $false -or $oldCore.matchesRecordedOutput -ne $false) { throw 'Legacy evaluation claimed a final output witness.' }
$inverse = Invoke-FrameCli $convert @{assets=$assets;request=@{from='Wgs84Ecef';to='J2000';epoch=$epoch;positionKm=$forward.positionKm}}
foreach ($axis in 'x','y','z') {
    if ([Math]::Abs($inverse.positionKm.$axis - $position[$axis]) -gt 1e-8) { throw "Inverse mismatch on $axis" }
}
$saved.assets.lsk.pin.validThroughUtc='2024-12-31'
$null = Invoke-FrameCli $reproduce $saved 'ReplayMismatch'
$saved.assets.lsk.pin.validThroughUtc='2025-12-31'
$saved.expectedPositionKm.x = '0000000000000000'
$null = Invoke-FrameCli $reproduce $saved 'OutputMismatch'
$saved.evaluation.modTod.x += 1
$null = Invoke-FrameCli $reproduce $saved 'ReplayMismatch'
$saved.assets.eop.content = [Convert]::ToBase64String([byte[]](1,2,3))
$null = Invoke-FrameCli $reproduce $saved 'Eop/HashMismatch'
$null = Invoke-FrameCli $convert @{assets=@{lsk=$assets.lsk;nutation=$assets.nutation};request=$request} 'MissingEop'
$epoch.utc.date='2004-04-08'
$null = Invoke-FrameCli $convert @{assets=$assets;request=$request} 'Terrestrial/OutsideEopCoverage'

# Cover all twenty ordered endpoint pairs, including TT-only routes that use no LSK.
$frames = @('J2000','Mod','Tod','Teme','Wgs84Ecef')
$tt = @{scale='Tt';nanoseconds='134509952570000000';utc=$null}
foreach ($i in 0..4) {
    foreach ($j in 0..4) {
        if ($i -eq $j) { continue }
        $low = [Math]::Min($i,$j)
        $high = [Math]::Max($i,$j)
        $needed = @{}
        if ($high -eq 4) { $needed.eop=$assets.eop; $needed.lsk=$assets.lsk }
        if ($low -lt 3 -and $high -gt 1) { $needed.nutation=$assets.nutation }
        $route = Invoke-FrameCli $convert @{assets=$needed;request=@{from=$frames[$i];to=$frames[$j];epoch=$tt;positionKm=$position}}
        if ($null -eq $route.positionKm.x) { throw "Missing position: $i $j" }
    }
}
Write-Output 'PASS  five-frame CLI: SOFA ECEF, reverse, stored schemas 2/3, missing/altered hashes at every stage, altered output/pin/payload rejection, 20 directed routes'
