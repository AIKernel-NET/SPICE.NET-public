#Requires -Version 7.1
# Run after a Release build. The default writes only in the ignored verification build directory.
param([string] $KernelStore = (Join-Path $PSScriptRoot 'bin/Release/cli-smoke-store'), [switch] $Fetch,
      [string] $GeometricLibrary, [string] $ReceptionLibrary)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$cli = Join-Path $PSScriptRoot '../../src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
if (-not (Test-Path -LiteralPath $cli -PathType Leaf)) { throw 'Build SPICE.NET.slnx -c Release first.' }
if ($GeometricLibrary -or $ReceptionLibrary) {
    if (-not ($GeometricLibrary -and $ReceptionLibrary)) { throw 'Supply both fixed Replay library paths.' }
    & "$PSScriptRoot/fixed-group-three-replays.ps1" -GeometricLibrary $GeometricLibrary -ReceptionLibrary $ReceptionLibrary
} elseif (($IsWindows -or $IsLinux) -and [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -eq 'X64') {
    & "$PSScriptRoot/fixed-group-three-replays.ps1" -ManagedOnly
}

function Invoke-CheckedCli([string[]] $Arguments, [string] $JsonText, [string] $ExpectedError, [switch] $RawResponse) {
    if ($JsonText) { $raw = $JsonText | dotnet $cli @Arguments }
    else { $raw = dotnet $cli @Arguments }
    $code = $LASTEXITCODE
    $envelope = $raw | ConvertFrom-Json
    if ($envelope.schemaVersion -ne 1 -or $envelope.command -cne $Arguments[0]) { throw "Unexpected envelope: $raw" }
    if ($ExpectedError) {
        if ($envelope.ok -ne $false -or $code -ne 2 -or $envelope.error -cne $ExpectedError -or
            $envelope.PSObject.Properties.Name -contains 'result' -or $envelope.PSObject.Properties.Name -contains 'value') {
            throw "Expected $ExpectedError, got $code and $raw"
        }
    }
    elseif ($envelope.ok -ne $true -or $code -ne 0) { throw "Command failed: $code $raw" }
    if ($RawResponse) { return [string]$raw }
    return $envelope
}

function Assert-Verification($Reply, [bool] $Verified) {
    if ($Reply.verifiedOriginalOutput -ne $Verified -or $Reply.matchesRecordedOutput -ne $Verified) {
        throw "Unexpected replay verification flags for $($Reply.command)."
    }
}

function Get-CheckedSouthPoleReplay([string] $Wire, [string] $AxisRadius) {
    $doc = [System.Text.Json.JsonDocument]::Parse($Wire)
    try {
        $replay = $doc.RootElement.GetProperty('replay')
        $radius = $replay.GetProperty('input').GetProperty('radiusFromAxis').GetDouble()
        $expectedBits = if ($AxisRadius -ceq '-0') { [long]::MinValue } else { 0L }
        if ([BitConverter]::DoubleToInt64Bits($radius) -ne $expectedBits) {
            $command = $doc.RootElement.GetProperty('command').GetString()
            throw "$command returned the wrong input radius bits for $AxisRadius."
        }
        if ($replay.GetProperty('algorithmVersion').GetString() -cne 'point-coordinates/3' -or
            $replay.GetProperty('expectedOutputSha256').GetString() -cne '5DBF3436020ADCE1AB58A4EFBB7BF735415B9C72423461B6DFD5B5B01473E442') {
            throw "Unexpected south pole replay for radius $AxisRadius."
        }
        return $replay.GetRawText()
    } finally { $doc.Dispose() }
}

function Test-CoordinateReplay([string] $Command, $Record, [string] $BitsField) {
    $wire = ConvertTo-Json $Record -Depth 12 -Compress
    $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Convert]::FromHexString($Record.$BitsField)))
    if ($Record.schemaVersion -ne 3 -or $Record.expectedOutputSha256 -cne $expectedHash) {
        throw "Unexpected SHA-256 for $Command."
    }
    $edited = $wire | ConvertFrom-Json
    $edited.expectedOutputSha256 = '0' * 64
    $null = Invoke-CheckedCli @($Command) (ConvertTo-Json $edited -Depth 12 -Compress) 'ReplayMismatch'
    $edited.PSObject.Properties.Remove('expectedOutputSha256')
    $null = Invoke-CheckedCli @($Command) (ConvertTo-Json $edited -Depth 12 -Compress) 'ReplayMismatch'
    # The previous schema stored these output bits without a digest.
    $edited.schemaVersion = 2
    $historical = Invoke-CheckedCli @($Command) (ConvertTo-Json $edited -Depth 12 -Compress)
    Assert-Verification $historical $true
    # The input-only schema predated both the version field and the output bits.
    $edited.PSObject.Properties.Remove('schemaVersion')
    $edited.PSObject.Properties.Remove($BitsField)
    if ($Command -eq 'precession-replay') {
        $edited.timeAlgorithmVersion = 'naif-lsk-nanoseconds/1'
        $edited.PSObject.Properties.Remove('ttPicosecondRemainder')
        $edited.epoch.PSObject.Properties.Remove('picosecondRemainder')
    }
    $historical = Invoke-CheckedCli @($Command) (ConvertTo-Json $edited -Depth 12 -Compress)
    Assert-Verification $historical $false
}

$null = Invoke-CheckedCli @('help')
$archives = [System.Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Fixtures/text-kernel-archives.json')))
try {
    foreach ($case in $archives.RootElement.GetProperty('success').EnumerateArray()) {
        $record = $case.GetProperty('record')
        $reply = Invoke-CheckedCli @('text-kernel-replay') $record.GetRawText()
        if (-not $reply.verifiedOriginalOutput -or $reply.replay.expectedSha256 -cne $record.GetProperty('expectedSha256').GetString()) {
            throw "Historical replay failed for $($case.GetProperty('name').GetString())."
        }
    }
} finally { $archives.Dispose() }
foreach ($case in @(
    @{ query = '{"operation":"UnknownOperation"}'; error = 'InvalidJson' }
    @{ query = '{"operation":"Radii","spacecraft":-42}'; error = 'InvalidQuery' }
)) {
    $request = '{"id":"absent","version":"1","setSha256":"unused","targetUtc":"2000-01-01T00:00:00Z","selection":{"roles":["missing"]},"query":' + $case.query + '}'
    $null = Invoke-CheckedCli @('db-text-kernel','absent','1024') $request $case.error
}
Write-Output 'PASS  historical text kernel replays, unknown operation and invalid query shape'
$geometry = Invoke-CheckedCli @('euler-to-matrix') '{"a":"X","b":"Y","c":"Z","angles":{"left":0.25,"middle":0.5,"right":1}}'
$geometryWire = ConvertTo-Json $geometry.replay -Depth 8 -Compress
Assert-Verification (Invoke-CheckedCli @('utility-replay') $geometryWire) $true
foreach ($field in 'schemaVersion','algorithmVersion','numericRuntime','request','kernel','inputSha256','expectedOutputSha256') {
    $missing = $geometryWire | ConvertFrom-Json
    $missing.PSObject.Properties.Remove($field)
    $null = Invoke-CheckedCli @('utility-replay') (ConvertTo-Json $missing -Depth 8 -Compress) 'InvalidJson'
}
$missing = $geometryWire | ConvertFrom-Json
$missing.request.PSObject.Properties.Remove('operation')
$null = Invoke-CheckedCli @('utility-replay') (ConvertTo-Json $missing -Depth 8 -Compress) 'InvalidJson'
Write-Output 'PASS  utility replay: seven required record fields and nested operation rejected individually'
$coordinate = Invoke-CheckedCli @('coordinate-convert') '{"point":{"x":3,"y":-4,"z":12,"system":"Rectangular"},"target":"Cylindrical"}'
if ($coordinate.point.system -cne 'Cylindrical' -or $coordinate.point.radiusFromAxis -ne 5 -or
    $coordinate.point.longitudeRad -le 4.7 -or $coordinate.point.z -ne 12) { throw 'Cylindrical coordinate mismatch.' }
$pointRecord = ConvertTo-Json $coordinate.replay -Depth 12 -Compress
Assert-Verification (Invoke-CheckedCli @('coordinate-replay') $pointRecord) $true
$coordinate.replay.expectedOutputSha256 = '0' * 64
$null = Invoke-CheckedCli @('coordinate-replay') (ConvertTo-Json $coordinate.replay -Depth 12 -Compress) 'ReplayMismatch'
$null = Invoke-CheckedCli @('coordinate-convert') '{"point":{"system":"Rectangular","x":1,"z":0},"target":"Spherical"}' 'InvalidJson'
$null = Invoke-CheckedCli @('coordinate-convert') '{"point":{"x":0,"y":0,"z":0},"target":"Rectangular"}' 'InvalidJson'
$null = Invoke-CheckedCli @('coordinate-convert') '{"point":{"system":"Spherical","radius":-1,"colatitudeRad":1,"longitudeRad":0},"target":"Rectangular"}' 'InvalidInput'
# Unmodified replay records captured with the original version 1 CLI on .NET 10.0.15/win-x64.
# Retain the original JSON numeric tokens, including the negative zero in record 2.
foreach ($wire in Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Fixtures/point-coordinate-v1.jsonl')) {
    $doc = [System.Text.Json.JsonDocument]::Parse([string]$wire)
    $saved = $doc.RootElement
    if ($saved.GetProperty('numericRuntime').GetString() -ceq $coordinate.replay.numericRuntime) {
        $legacy = Invoke-CheckedCli @('coordinate-replay') $wire
        Assert-Verification $legacy $true
        if ($legacy.replay.algorithmVersion -cne 'point-coordinates/1' -or
            $legacy.replay.expectedOutputSha256 -cne $saved.GetProperty('expectedOutputSha256').GetString()) {
            throw 'Historical coordinate replay was reissued under a different convention.'
        }
    } else {
        $null = Invoke-CheckedCli @('coordinate-replay') $wire 'ReplayMismatch'
    }
    $request = '{"point":' + $saved.GetProperty('input').GetRawText() + ',"target":' + $saved.GetProperty('target').GetRawText() + '}'
    $fresh = Invoke-CheckedCli @('coordinate-convert') $request
    if ($fresh.replay.algorithmVersion -cne 'point-coordinates/3' -or $fresh.replay.schemaVersion -ne 1 -or
        $fresh.replay.expectedOutputSha256 -ceq $saved.GetProperty('expectedOutputSha256').GetString()) {
        throw 'Expected a new coordinate digest under convention 3.'
    }
    Assert-Verification (Invoke-CheckedCli @('coordinate-replay') (ConvertTo-Json $fresh.replay -Depth 12 -Compress)) $true
    $null = Invoke-CheckedCli @('coordinate-replay') ($wire.Replace($saved.GetProperty('expectedOutputSha256').GetString(), '0' * 64)) 'ReplayMismatch'
    $null = Invoke-CheckedCli @('coordinate-replay') ($wire.Replace('point-coordinates/1','point-coordinates/2')) 'ReplayMismatch'
    $null = Invoke-CheckedCli @('coordinate-replay') ($wire.Replace('point-coordinates/1','point-coordinates/99')) 'ReplayMismatch'
    $doc.Dispose()
}
foreach ($axisRadius in @('-0','0')) {
    $request = '{"point":{"system":"Cylindrical","radiusFromAxis":' + $axisRadius + ',"longitudeRad":1,"z":-1},"target":"Spherical"}'
    $wire = Invoke-CheckedCli @('coordinate-convert') $request -RawResponse
    $record = Get-CheckedSouthPoleReplay $wire $axisRadius
    $replayed = Invoke-CheckedCli @('coordinate-replay') $record -RawResponse
    $null = Get-CheckedSouthPoleReplay $replayed $axisRadius
    Assert-Verification ($replayed | ConvertFrom-Json) $true
    $south = $wire | ConvertFrom-Json
    if ($south.point.colatitudeRad -ne [Math]::PI) {
        throw "Unexpected spherical south pole for radius $axisRadius."
    }
    $same = Invoke-CheckedCli @('coordinate-convert') (ConvertTo-Json @{point=$south.point; target='Spherical'} -Compress)
    if ($same.replay.expectedOutputSha256 -cne $south.replay.expectedOutputSha256) { throw 'Unstable south pole.' }
}
$orbitStore = Join-Path $PSScriptRoot 'bin/Release/cli-smoke-gm'
$null = [IO.Directory]::CreateDirectory($orbitStore)
$gmFile = Join-Path $orbitStore 'reference-gm.txt'
[IO.File]::WriteAllBytes($gmFile, [Text.Encoding]::ASCII.GetBytes('3.9860043543609598E+05'))
$gmPin = @($orbitStore,'earth-gm-example','prop2b-1.1.1','https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/prop2b_c.html',
    'BE3F8CF65805331B95C727EC31DBFFD952DAC7C3996F6E540438146B7FEE6A74','128')
$null = Invoke-CheckedCli (@('asset-register') + $gmPin + @($gmFile,'2026-12-03T00:00:00Z'))
$orbit = @{elements=@{semiMajorAxisKm=12000;eccentricity=.42;inclinationRad=.5;ascendingNodeRad=.1;argumentOfPeriapsisRad=.3;
    meanAnomalyRad=0;epochTdbSeconds=0};targetTdbSeconds=3600;settings=@{anomalyToleranceRad=1e-12;maxIterations=64}}
$batchInput = @{validFromTdbSeconds=-86400;validThroughTdbSeconds=86400;maxDegreeOfParallelism=4;maxObjects=2;objects=@($orbit,$orbit)}
$orbits = Invoke-CheckedCli (@('orbit-batch') + $gmPin) (ConvertTo-Json $batchInput -Depth 10 -Compress)
if ($orbits.results.Count -ne 2) { throw 'Missing batch positions.' }
$entry = $orbits.results[0]
$replayRecord = ConvertTo-Json $entry.replay -Depth 12 -Compress
$redone = Invoke-CheckedCli @('orbit-replay') $replayRecord
if ($redone.verifiedOriginalOutput -ne $true -or
    (ConvertTo-Json $entry.state -Compress) -cne (ConvertTo-Json $redone.state -Compress)) { throw 'Orbit replay differed.' }
$null = Invoke-CheckedCli (@('orbit-replay') + $gmPin + @('-86400','90000')) $replayRecord 'AssetMismatch'
$legacy = $replayRecord | ConvertFrom-Json
$legacy.schemaVersion = 1
foreach ($field in 'gravityContent','expectedState','expectedDiagnostics') { $legacy.PSObject.Properties.Remove($field) }
$legacyJson = ConvertTo-Json $legacy -Depth 12 -Compress
$null = Invoke-CheckedCli @('orbit-replay') $legacyJson 'InvalidRecord'
$recomputed = Invoke-CheckedCli (@('orbit-replay') + $gmPin + @('-86400','86400')) $legacyJson
if ($recomputed.verifiedOriginalOutput -ne $false) { throw 'Legacy orbit input was labeled as verified.' }
$entry.replay.expectedState.positionKm.x = '0000000000000000'
$null = Invoke-CheckedCli @('orbit-replay') (ConvertTo-Json $entry.replay -Depth 12 -Compress) 'OutputMismatch'
$batchInput.maxObjects = 1
$null = Invoke-CheckedCli (@('orbit-batch') + $gmPin) (ConvertTo-Json $batchInput -Depth 10 -Compress) 'ObjectLimitExceeded'
# An invalid route makes the order observable. Object count and null checks must run before route validation.
$batchInput.engineOptions = @{engine='Geodesic';dispatch='Chunked';maxDegreeOfParallelism=4;chunkSize=0}
$null = Invoke-CheckedCli (@('orbit-batch') + $gmPin) (ConvertTo-Json $batchInput -Depth 10 -Compress) 'ObjectLimitExceeded'
$batchInput.objects = @($null)
$null = Invoke-CheckedCli (@('orbit-batch') + $gmPin) (ConvertTo-Json $batchInput -Depth 10 -Compress) 'InvalidArguments'
$point = Invoke-CheckedCli @('wgs84-to-ecef','0','0','0')
if ($point.result.cartesian.xKm -ne 6378.137) { throw 'Incorrect equatorial radius.' }
$inverse = Invoke-CheckedCli @('wgs84-to-geodetic','2000','3000','5244')
$record = ConvertTo-Json $inverse.replay -Depth 12 -Compress
$again = Invoke-CheckedCli @('wgs84-replay') $record
if ($again.result.geodetic.heightKm -ne $inverse.result.geodetic.heightKm) { throw 'WGS84 replay failed.' }
Assert-Verification $again $true
Test-CoordinateReplay 'wgs84-replay' $inverse.replay 'expectedOutputBits'
$inverse.replay.expectedOutputBits = '00'
$null = Invoke-CheckedCli @('wgs84-replay') (ConvertTo-Json $inverse.replay -Depth 12 -Compress) 'ReplayMismatch'
$null = Invoke-CheckedCli @('wgs84-to-geodetic','0','0','0') '' 'OutsideDomain'
$null = Invoke-CheckedCli @('wgs84-replay') '{"ellipsoid":null}' 'InvalidJson'
$null = Invoke-CheckedCli @('wgs84-replay') ($record.Replace('"maxIterations":16','"maxIterations":16,"maxIterations":16')) 'InvalidJson'
$rotated = Invoke-CheckedCli @('precession','J2000ToMod','0','1','2','3')
$repeated = Invoke-CheckedCli @('precession-replay') (ConvertTo-Json $rotated.replay -Depth 12 -Compress)
if ($repeated.positionKm.z -ne 3 -or $rotated.replay.ttNanoseconds -isnot [string]) { throw 'Epoch representation or replay failed.' }
Assert-Verification $repeated $true
Test-CoordinateReplay 'precession-replay' $rotated.replay 'expectedPositionBits'
$rotated.replay.expectedPositionBits = '00'
$null = Invoke-CheckedCli @('precession-replay') (ConvertTo-Json $rotated.replay -Depth 12 -Compress) 'ReplayMismatch'

if ($KernelStore) {
    $pin = @($KernelStore,'NAIF-LSK','naif0012','https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls',
        '678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B','65536')
    if ($Fetch) {
        $fetched = Invoke-CheckedCli (@('asset-fetch') + $pin)
    }
    else {
        $fixture = Join-Path $PSScriptRoot 'Fixtures/naif0012.tls'
        $fetched = Invoke-CheckedCli (@('asset-register') + $pin + @($fixture,'2026-12-03T00:00:00Z'))
    }
    $loaded = Invoke-CheckedCli (@('asset-load') + $pin)
    if ($fetched.registration.length -ne 5257 -or $loaded.registration.pin.sha256 -cne $pin[4]) { throw 'Invalid LSK receipt.' }
    $bounds = @('1972-01-01','2017-12-31')
    $request = '{"input":{"scale":"Utc","nanoseconds":null,"utc":{"date":"2016-12-31","hour":23,"minute":59,"second":60,"nanosecond":0}},"target":"Tai","maxIterations":8}'
    $value = Invoke-CheckedCli (@('time-convert') + $pin + $bounds) $request
    if ($value.value.nanoseconds -cne '536500836000000000') { throw 'Unexpected leap instant.' }
    $record = ConvertTo-Json $value.replay -Depth 12 -Compress
    $replay = Invoke-CheckedCli @('time-replay') $record
    if ($replay.verifiedOriginalOutput -ne $true -or $replay.value.nanoseconds -cne $value.value.nanoseconds) { throw 'Time replay failed.' }
    Assert-Verification $replay $true
    $timeStoreReplay = @('time-replay') + $pin + $bounds
    $edited = $record | ConvertFrom-Json
    # TAI = 1, 536500836000000000 ns, 0 ps. These integers are encoded big-endian.
    $timeHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Convert]::FromHexString('00000001077208AAF77AE80000000000')))
    if ($edited.schemaVersion -ne 3 -or $edited.evaluation.schemaVersion -ne 2 -or
        $edited.evaluation.expectedOutputSha256 -cne $timeHash) { throw 'Incorrect time output witness.' }
    $checked = Invoke-CheckedCli $timeStoreReplay (ConvertTo-Json $edited.evaluation -Depth 12 -Compress)
    Assert-Verification $checked $true
    $edited.evaluation.expectedOutputSha256 = '0' * 64
    $null = Invoke-CheckedCli @('time-replay') (ConvertTo-Json $edited -Depth 12 -Compress) 'ReplayMismatch'
    $edited.evaluation.PSObject.Properties.Remove('expectedOutputSha256')
    $null = Invoke-CheckedCli @('time-replay') (ConvertTo-Json $edited -Depth 12 -Compress) 'ReplayMismatch'
    # Stored schema 2 carried the expected TimeValue. Its evaluation alone had no output witness.
    $edited.schemaVersion = 2
    $edited.evaluation.PSObject.Properties.Remove('schemaVersion')
    $historical = Invoke-CheckedCli @('time-replay') (ConvertTo-Json $edited -Depth 12 -Compress)
    Assert-Verification $historical $true
    $historical = Invoke-CheckedCli $timeStoreReplay (ConvertTo-Json $edited.evaluation -Depth 12 -Compress)
    Assert-Verification $historical $false
    # A valid, larger LSK has extra comments after its final \begintext. Its Base64 snapshot exceeds 64 KiB.
    $large = $record | ConvertFrom-Json
    $content = [byte[]]([Convert]::FromBase64String($large.lsk.content) + [Text.Encoding]::ASCII.GetBytes(('Comment.' * 8192)))
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($content))
    $large.lsk.content = [Convert]::ToBase64String($content)
    $large.lsk.pin.sha256 = $digest
    $large.evaluation.kernel.sha256 = $digest
    $large.maxAssetBytes = $content.Length
    $largeJson = ConvertTo-Json $large -Depth 12 -Compress
    if ($largeJson.Length -le 65536) { throw 'Large replay fixture is too small.' }
    $largeReply = Invoke-CheckedCli @('time-replay') $largeJson
    if ($largeReply.verifiedOriginalOutput -ne $true) { throw 'Large standalone replay failed.' }
    $value.replay.expectedValue.picosecondRemainder = 1
    $null = Invoke-CheckedCli @('time-replay') (ConvertTo-Json $value.replay -Depth 12 -Compress) 'OutputMismatch'
    $value.replay.expectedValue.picosecondRemainder = 0
    $value.replay.lsk.pin.validThroughUtc = '2018-12-31'
    $null = Invoke-CheckedCli @('time-replay') (ConvertTo-Json $value.replay -Depth 12 -Compress) 'ReplayKernelMismatch'
    $null = Invoke-CheckedCli (@('time-convert') + $pin + $bounds) ($request.Replace('2016-12-31','2016-12-30')) 'InvalidUtcLabel'
    Write-Output 'PASS  time replay: UTC leap, stored schemas 2/3, missing/altered output hash, picosecond and pin tamper rejection'
}
Write-Output 'PASS  orbit record-only replay: six state components, all diagnostics, altered expected position rejected'
Write-Output 'PASS  CLI help, WGS84 and precession schemas 1/2/3, independent SHA-256 check, JSON validation and failure envelopes'
