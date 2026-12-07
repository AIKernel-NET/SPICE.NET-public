# SPICE.NET

SPICE.NET is a .NET port of the SPICE toolkit developed by NASA/JPL's Navigation and Ancillary Information Facility (NAIF). Its C# core provides the managed Meridian and Geodesic engines. An optional adapter calls the official NAIF CSPICE C binary for geometric SPK states and elliptic two-body propagation. [Engine selection, installation and credits](docs/design/cspice-abi.md) · [Three-engine DE440s comparison](docs/development/evidence/three-engines-20261205/accuracy.md)

[日本語](README-jp.md) · [Two-body equations (Japanese)](docs/design/two-body.md) · [Verification results (Japanese)](docs/development/evidence/two-body-20261203/README.md) · [Lean proof ledger (Japanese)](lean/README.md)

Version 0.1.0 implements a verified subset of the SPICE toolkit in .NET. It includes registered text kernels, type 1 spacecraft clocks, IAU body rotations and SPK evaluation with supported reception corrections. The optional Monolith Capability exposes seven operations. See the [verified scope and compatibility notes](docs/release-notes/0.1.0.md) and [security reporting policy](SECURITY.md).

## Repository layout

The DB loader and manager register immutable sets of pinned assets and can fetch missing members over HTTPS. Time, frame, two-body and SGP4 calculations can run against a registered set and replay from a standalone record. [DB design](docs/design/db-manager.md) · [CLI commands](skills/spice-net-cli/references/database.md)

- `src/SPICE.NET.Core` contains the CPU orbital dynamics engine and its contracts. Applications can use it on its own.
- `src/SPICE.NET.Cspice` contains the optional .NET adapter. Supply the CSPICE N0067 shared library separately.
- `src/SPICE.NET.Data` manages the source, version, validity interval and SHA-256 of the data assets used in a calculation.
- `src/SPICE.NET.Provider` contains the project scaffold for AIKernel integration.
- `src/SPICE.NET.Capability` packages the managed SDK for AIKernel and Monolith on .NET 11. [Operations and installation](docs/design/capability.md)
- `src/SPICE.NET.Mcp` exposes the same seven operations over local MCP stdio on .NET 11. [Build, tool arguments and Replay](skills/spice-net-mcp/SKILL.md)
- `tests/SPICE.NET.Validation` compares results with analytical solutions, published reference values and replayed computations.
- `lean` contains the mathematical proofs and the ledger of outstanding proof obligations.

## Quick start

SPICE.NET targets .NET 10. Run these commands from the repository root to check the analytical solution, conserved quantities, individual components of a published CSPICE example, and agreement between sequential, parallel and replayed results. The verification program runs offline with the included fixtures.

```console
dotnet build SPICE.NET.slnx -c Release
dotnet run --project tests/SPICE.NET.Validation/SPICE.NET.Validation.csproj -c Release --no-build
```

Run the CLI smoke test with PowerShell 7.1 or later. Its replay checks use the .NET 5 hexadecimal conversion and SHA-256 APIs.

```console
pwsh -NoProfile -File tests/SPICE.NET.Validation/cli-smoke.ps1
```

## Propagate an elliptic two-body orbit

The CPU implementation propagates classical orbital elements in J2000 inertial axes centered on the gravitating body. Supply epochs in TDB seconds past J2000, distances in km, velocities in km/s and angles in radians. The supported eccentricity range is 0 through 0.9 inclusive. If an input falls outside the supported range, the result carries an error code.

The example uses Earth's gravitational parameter (GM) from NAIF's published example. The SHA-256 covers the ASCII bytes of the numerical literal. The validity interval and orbital elements are specific to this example.

```csharp
using SpiceNet.Core;

var status = GravityAsset.Load("earth-gm-example", "prop2b_c-1.1.1",
    new Uri("https://naif.jpl.nasa.gov/pub/naif/toolkit_docs/C/cspice/prop2b_c.html"),
    "BE3F8CF65805331B95C727EC31DBFFD952DAC7C3996F6E540438146B7FEE6A74",
    -86400, 86400, "3.9860043543609598E+05"u8, out var gravity);
if (status != GravityAssetStatus.Success)
    throw new InvalidOperationException(status.ToString());

var elements = new EllipticElements(12000, 0.42, 0.5, 0.1, 0.3, 0, 0);
var result = TwoBodyPropagator.Propagate(elements, 3600, gravity!, new SolverSettings(1e-12, 64));
if (!result.IsSuccess)
    throw new InvalidOperationException(result.Error.ToString());
Console.WriteLine(result.State!.PositionKm);
```

`GravityAssetCatalog` is a read-only snapshot keyed by asset ID and version. `GravityAssetLoader.FetchAsync` retrieves a scalar from the HTTPS URL in a trusted manifest, verifies the SHA-256 and returns an updated snapshot. The payload is an ASCII decimal number, limited to 128 bytes including any trailing newline.

To save a standalone replay, serialize `StoredPropagationReplay.Capture(result, gravityContent)`, where `gravityContent` holds the original GM bytes. After deserialization, `Reproduce(out var replayed)` verifies the embedded asset, recomputes the state and compares the state and diagnostics bit for bit.

## Time, coordinates and data assets

Use the managed time converter for modern UTC (including leap-second labels), TAI, TT and geocentric TDB. Load the versioned NAIF leap-seconds kernel with an explicit trusted date range. For geocentric positions the classical frame transformations cover J2000, MOD, TOD, TEME and Earth-fixed axes with the specified Earth orientation data. The WGS 84 ellipsoid converts Earth-fixed Cartesian positions to and from geodetic latitude, longitude and ellipsoidal height. See the [time conventions](docs/design/time-scales.md), [frame conventions and example](docs/design/frame-chain.md), and [validation results](docs/development/evidence/time-frames-20261203/README.md).

The command-line tool can fetch or register a pinned asset, verify it on load, convert time or coordinates, propagate ordered two-body batches and replay results. Its agent guide defines the JSON, units, exit codes and runnable examples. [CLI skill](skills/spice-net-cli/SKILL.md) · [Asset store](docs/design/kernel-store.md)

Batch callers choose a maximum degree of parallelism and object limit. The development tests compare up to 512 objects at limits of 1, 2 and 4; performance and numerical agreement at production concurrency of 40 await measurement. [Batch API and measurements](docs/design/batch.md)

SGP4 accepts two- or three-line TLEs, verifies both checksums and propagates geocentric TEME position and velocity with an explicit WGS-72 or WGS-84 constant set. The verification suite compares near-Earth and deep-space evaluations with published Vallado states. [CLI example](skills/spice-net-cli/references/sgp4.md) · [Verification scope and results](docs/development/evidence/sgp4-revisions-20261203/README.md)

The SDK and CLI convert points between rectangular, latitudinal, cylindrical and spherical coordinates. They also compute the union, intersection, difference and containment of closed ET windows. Both operations support replay. [Point coordinates](skills/spice-net-cli/references/point-coordinates.md) · [Time windows](skills/spice-net-cli/references/windows.md)

The CLI evaluates geometric SPK states and analyzes sampled orbit histories. AIKernel Provider integration, numerical integration and the Python wrapper are planned work.

## Acknowledgments and license

We thank NASA/JPL's Navigation and Ancillary Information Facility (NAIF) for publishing SPICE kernel formats and computational references, and JPL Solar System Dynamics for its ephemerides and celestial mechanics resources. Each external asset used in a calculation has its own recorded source and version. [NAIF SPICE](https://naif.jpl.nasa.gov/naif/) · [JPL Solar System Dynamics](https://ssd.jpl.nasa.gov/)

Copyright 2026 SPICE.NET contributors. The code is licensed under the [Apache License 2.0](LICENSE).
