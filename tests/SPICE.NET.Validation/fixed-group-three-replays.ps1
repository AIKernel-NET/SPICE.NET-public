#Requires -Version 7.1
# Full suite: supply both pinned libraries (on Linux the two paths may be equal).
[CmdletBinding(DefaultParameterSetName='Native')]
param(
    [Parameter(Mandatory, ParameterSetName='Native')][string] $GeometricLibrary,
    [Parameter(Mandatory, ParameterSetName='Native')][string] $ReceptionLibrary,
    [Parameter(Mandatory, ParameterSetName='Managed')][switch] $ManagedOnly
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$cli = Join-Path $PSScriptRoot '../../src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
if ($IsWindows) {
    $platform = 'windows'
    $archiveHash = '453FA19EE2F515B9C36861B663FD622A8C7D26C0F2B9FA46A0499BD89E756357'
} elseif ($IsLinux) {
    $platform = 'linux'
    $archiveHash = 'D17D9DAB795BC35AE47C6BE659EED4BDE98C444BF5D4A33D1C360DD471419133'
} else { throw 'Fixed records were issued on Windows and Linux x64.' }
$bundle = Join-Path $PSScriptRoot "Fixtures/group-three-replays-$platform.zip"
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $bundle).Hash -cne $archiveHash) { throw 'Fixed Replay archive changed.' }
$archive = [IO.Compression.ZipFile]::OpenRead($bundle)
$previousLibrary = $env:SPICENET_CSPICE_LIBRARY
try {
    if ($archive.Entries.Count -ne 8) { throw 'Expected eight issuer records.' }
    $runtimes = @(dotnet --list-runtimes)
    foreach ($entry in $archive.Entries) {
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $wire = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $stored = $wire | ConvertFrom-Json
        $command = if ($stored.schemaVersion -eq 4) { 'text-kernel-replay' } else { 'db-calculation-replay' }
        $hostArgs = @()
        if ($stored.provenance.cspice) {
            if ($ManagedOnly) { continue }
            $path = if ($stored.schemaVersion -eq 2) { $GeometricLibrary } else { $ReceptionLibrary }
            if ((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -cne $stored.provenance.cspice.librarySha256) {
                throw "Library digest differs from the issuer for $($entry.Name)."
            }
            $env:SPICENET_CSPICE_LIBRARY = (Resolve-Path -LiteralPath $path).Path
        }
        if ($command -eq 'db-calculation-replay') {
            if ($stored.numericRuntime -notmatch '^\.NET ([0-9.]+)/') { throw 'Expected an issuer runtime.' }
            $version = $Matches[1]
            if ($runtimes -like "Microsoft.NETCore.App $version *") {
                $hostArgs = @('exec', '--fx-version', $version)
            } elseif ($ManagedOnly) {
                $failure = ($wire | dotnet $cli $command) | ConvertFrom-Json
                if ($LASTEXITCODE -ne 2 -or $failure.error -cne 'ReplayEnvironmentMismatch') {
                    throw "Expected a runtime mismatch for $($entry.Name)."
                }
                Write-Output "PASS  runtime mismatch for $($entry.Name) (issuer .NET $version unavailable)"
                continue
            } else { throw "Full fixed Replay validation requires the issuer runtime .NET $version." }
        }
        $raw = $wire | dotnet @hostArgs $cli $command
        if ($LASTEXITCODE -ne 0) { throw "Fixed $($entry.Name) failed: $raw" }
        $doc = [System.Text.Json.JsonDocument]::Parse([string]$raw)
        try {
            $reply = $doc.RootElement
            if (-not $reply.GetProperty('ok').GetBoolean() -or $reply.GetProperty('replay').GetRawText() -cne $wire) {
                throw "Reissued archive differs for $($entry.Name)."
            }
            if ($command -eq 'db-calculation-replay' -and -not $reply.GetProperty('matchesRecordedOutput').GetBoolean()) {
                throw "State differs for $($entry.Name)."
            }
        } finally { $doc.Dispose() }
        if ($stored.schemaVersion -eq 2) {
            $original = $stored.expected.spkSeriesSha256
            $changed = $wire.Replace($original, ('0' * 64))
            if ($wire -ceq $changed) { throw 'Expected a changed output witness.' }
            $failure = ($changed | dotnet @hostArgs $cli $command) | ConvertFrom-Json
            if ($LASTEXITCODE -ne 2 -or $failure.ok -or $failure.error -cne 'ReplayOutputMismatch' -or
                ($failure.PSObject.Properties.Name | Where-Object { $_ -in 'result','results','state','value','replay' })) {
                throw "A mismatched $($entry.Name) must return only a failure."
            }
        }
        Write-Output "PASS  fixed $platform $($entry.Name)"
    }
} finally {
    $archive.Dispose()
    $env:SPICENET_CSPICE_LIBRARY = $previousLibrary
}
