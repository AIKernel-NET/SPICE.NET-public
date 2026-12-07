# Two-body batches and replay

Build the CLI in Release from the checkout first. All commands below use
`dotnet src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll` as the launcher.
Use a trusted GM scalar in km³/s² with its own pin. A single-object request is a batch
with one entry. Times are TDB seconds since J2000, angles are radians and the central-body-relative axes are J2000.

For an offline example, use the ASCII bytes of `3.9860043543609598E+05`
from NAIF's published prop2b example, without a newline. The expected digest
below identifies those bytes. Record the acquisition time of your snapshot.

```powershell
$cli = 'src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll'
$work = [IO.Directory]::CreateTempSubdirectory('spice-orbit-').FullName
$raw = Join-Path $work gm.txt
[IO.File]::WriteAllBytes($raw, [Text.Encoding]::ASCII.GetBytes('3.9860043543609598E+05'))
$pin = @((Join-Path $work store), 'earth-gm-example', 'prop2b-1.1.1',
    'https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/prop2b_c.html',
    'BE3F8CF65805331B95C727EC31DBFFD952DAC7C3996F6E540438146B7FEE6A74', '128')
dotnet $cli asset-register @pin $raw ([DateTime]::UtcNow.ToString('o'))
if ($LASTEXITCODE -ne 0) { throw 'GM registration failed' }
$request = @{
    validFromTdbSeconds = -86400; validThroughTdbSeconds = 86400
    maxDegreeOfParallelism = 4; maxObjects = 24
    objects = @(@{
        elements = @{ semiMajorAxisKm = 12000; eccentricity = 0.42; inclinationRad = 0.5
            ascendingNodeRad = 0.1; argumentOfPeriapsisRad = 0.3; meanAnomalyRad = 0; epochTdbSeconds = 0 }
        targetTdbSeconds = 3600
        settings = @{ anomalyToleranceRad = 1e-12; maxIterations = 64 }
    })
}
$json = $request | ConvertTo-Json -Depth 8 -Compress
$batchJson = $json | dotnet $cli orbit-batch @pin
if ($LASTEXITCODE -ne 0) { throw $batchJson }
$batch = [System.Text.Json.JsonDocument]::Parse([string]$batchJson)
$saved = $batch.RootElement.GetProperty('results')[0].GetProperty('replay').GetRawText()
$repeated = $saved | dotnet $cli orbit-replay
if ($LASTEXITCODE -ne 0) { throw $repeated }
$repeated
```

Use `results[i].state.positionKm` and `velocityKmPerSecond` for the requested object;
the order matches the input array. `diagnostics` contains numerical estimates.
Save the raw `replay` object from each member to preserve binary64 precision. Schema 2
contains the original GM bytes, source, digest and coverage, numerical settings, runtime,
and the expected six binary64 state components and diagnostics. The replay command reads
this record on stdin, verifies the GM digest, propagates and compares every output bit.
An `OutputMismatch` returns exit code 2 with no state. Legacy schema 1 records require the
original store, pin and interval and only support recomputation. On a member failure, `failedIndex` is the
lowest failing index and `objectError` is the cause. A size/option violation or an
invalid asset also yields exit code 2 with no partial states.

When `objectError` is `IterationLimit`, read `iterationLimitCause`. The value
`IterationBudgetExhausted` means the solver used the requested number of iterations.
`NumericalResolutionStall` means binary64 rounding made the midpoint equal to an
endpoint before the requested accuracy was reached. Increasing the limit cannot
subdivide that interval further.

Choose `maxDegreeOfParallelism` and `maxObjects` for the machine and job. The
development checks exercise limits of 1, 2 and 4 workers. A 40-worker configuration
is supported; production throughput and bitwise reproducibility at 40 remain unmeasured.

### Selecting the official C engine

Set `SPICENET_CSPICE_LIBRARY` on the CLI host to the absolute path of a CSPICE N0067 shared library. Set the top-level worker count to 1 and include the following in the request.

```json
"engineOptions": {"engine":"Cspice","dispatch":"Direct","maxDegreeOfParallelism":1,"chunkSize":1,"failurePolicy":"StrictFailClosed"}
```

The returned state comes from NAIF's `conics_c`. Diagnostics include the managed reference solver's iteration count and error estimates, with the measured position and velocity differences added. The iteration limit applies to that reference solver. The CSPICE batch fails if a member exceeds its requested tolerance. Schema 3 replay verifies the recorded toolkit version, binary SHA-256, gravity pin, state and diagnostics. Use the same library when running `orbit-replay`, including when replaying without a store. [Adapter installation and supported configurations](../../../docs/design/cspice-abi.md)

If the configured library is absent, `orbit-replay` reports `CspiceLibraryNotFound`
and exits with code 2 for both standalone and store-backed replay.
