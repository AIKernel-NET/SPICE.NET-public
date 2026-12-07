---
name: spice-net-mcp
description: Call SPICE.NET over local MCP stdio for ephemerides, time, frames, coordinates, PCK constants, spacecraft clocks and closed time windows with reproducible SDK results.
---

# SPICE.NET over MCP

Build the server with `dotnet build src/SPICE.NET.Mcp -c Release` using the .NET 11 SDK. Configure the client's stdio command as `dotnet`, with the built `SPICE.NET.Mcp.dll` as its sole argument. Set `SPICENET_DB_ROOT` in the server process to the operator's registered SPICE.NET asset store. Start a session and use `tools/list` to discover the available names. All seven tools accept one object argument named `request`.

| Tool | Request |
| --- | --- |
| `spice.spk` | Evaluate the target relative to the observer at the selected UTC epoch. In `query` supply `targetNaifId`, `observerNaifId`, `frameNaifId`, and optional reception `correction` (`NONE`, `LT`, `LT+S`, `CN`, `CN+S`). Output units are km and km/s. |
| `spice.time` | Convert the selected UTC epoch with `query.target` and `query.maxIterations`. |
| `spice.frame` | Rotate `query.positionKm` at the selected epoch from `query.from` to `query.to`. |
| `spice.pck` | Read body radii, GM, pole or meridian coefficients, or IAU rotation from an ordered text-kernel selection. |
| `spice.sclk` | Convert a type 1 spacecraft clock with an ordered selection and clock query, e.g. `{"operation":"TicksToEt","spacecraft":-82,"number":1.25}`. |
| `spice.coordinates` | Convert a point with `point` and `target`. Use km and radians. |
| `spice.window` | Compute closed ET interval union, intersection, difference or membership. |

For time, frame, SPK, PCK and SCLK, request the operator's registered `id`, `version`, `setSha256` and an in-coverage `targetUtc`. Asset provenance and hash checks run in the SDK. PCK and SCLK also take `selection` containing ordered `roles` or `metaKernelRole`. [Capability request contract](../../docs/design/capability.md)

To get the Moon relative to Earth, select a registered SPK set covering the epoch. Call `spice.spk` with the four selection fields and `"query":{"targetNaifId":301,"observerNaifId":399,"frameNaifId":1,"correction":"NONE"}`. Choose a reception correction explicitly when the requested observable requires it. To transform the resulting J2000 position to MOD, pass the same epoch and position to `spice.frame` with a registered set covering that frame calculation. A position-frame transform takes the position vector only.

For an asset-free example, call `spice.window` with `{"request":{"operation":"Intersection","left":[{"start":1,"end":5}],"right":[{"start":3,"end":7}]}}`. The common interval is [3, 5].

Read the first text content block as JSON. A successful response contains `result` and the standalone SDK `replay`. Preserve its exact text to verify the response and Replay SHA-256 values under MCP `_meta.outputHash` and `_meta.replayLogHash`. On `isError`, read the typed `error` code and stop the calculation. For a missing set or coefficient, obtain a verified covering registration before retrying. Each Capability request has a 64 KiB UTF-8 limit.
