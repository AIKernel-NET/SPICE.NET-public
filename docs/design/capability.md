# SPICE.NET Capability 0.1.0

The managed module exposes seven operations to AIKernel 0.4.0 and Monolith 0.0.0 on .NET 11. The installed ROM lists the operation identifiers in `ProvidedOperations`. Clients, including MCP adapters, should discover the identifiers there.

| Operation | JSON in the `request` argument |
| --- | --- |
| `spice.coordinates` | Same `point` and `target` as CLI `coordinate-convert`. |
| `spice.window` | SDK `WindowRequest` with `operation`, `left`, and `right`. |
| `spice.time` | DB selection and `query` with `target`, `maxIterations`. |
| `spice.frame` | DB selection and `query` with `from`, `to`, `positionKm`. |
| `spice.spk` | DB selection and `query` with `targetNaifId`, `observerNaifId`, `frameNaifId`, and optional `correction` as in `db-spk`. |
| `spice.pck` | DB selection, `selection` for ordered text kernels, and a text-kernel `query` for radii, GM, pole, meridian or IAU rotation. A generic `Variable` query returns `InvalidQuery`. |
| `spice.sclk` | Same selection fields and a spacecraft clock `query` as in CLI `db-text-kernel`. |

The operator sets `SPICENET_DB_ROOT` to the absolute directory containing the registered asset store. Each DB selection supplies `id`, `version`, `setSha256`, and `targetUtc`. A text selection names one role in `roles` or a registered `metaKernelRole` whose list defines the load order. The SDK checks registrations, coverage, source and content pins.

Send a host `CapabilityInvocationRequest` with `CapabilityId` set to `spice.net`, `Operation` set to a ROM identifier, and the JSON input string in `Arguments.request`. A success puts a compact JSON object containing `schemaVersion`, `result`, and the complete SDK `replay` in `Metadata.response`.

## Hashes and failures

`OutputHash` is the lowercase SHA-256 of the entire UTF-8 response string. A successful SPICE.NET module call sets `ReplayLogHash` to the lowercase SHA-256 of the exact UTF-8 JSON value of the top-level `replay` field. These canonical bytes for schema 1 start with the opening brace of that value and end with its matching closing brace. They use the module's compact SDK wire format with emitted property order, escaping, signed zeros, number spellings and decimal-string Int64 fields preserved. The field name, surrounding envelope, BOM and trailing newline are excluded. Extract the original token bytes when verifying a receipt. The SDK Replay retains its own numerical witness and runtime rules.

Module results are independent of the request's `ReplayLogHash`. A module failure returns its `ErrorCode`, null `ReplayLogHash`, null `OutputHash`, null `ErrorMessage`, and empty metadata. Free-form SDK detail can contain member identifiers and names taken from kernel data. Only structured error codes cross this boundary. An `OperationCanceledException` propagates to the caller.

AIKernel 0.4.0 supplies a nullable `ReplayLogHash` in both envelopes. Monolith forwards the module's result after a successful dispatch. Its own invocation refusals, such as `OPERATION_UNAVAILABLE`, can echo the caller's hash. A mount denied during policy verification can fail before any module result exists. The SPICE.NET content-hash contract applies to results issued by the module.

| Module error code | Condition |
| --- | --- |
| `InvalidArguments` | Wrong capability identity, missing or extra arguments, malformed JSON, or input that does not match the operation's wire schema. |
| `RequestTooLarge` | The UTF-8 JSON request exceeds 65,536 bytes. |
| `UnsupportedOperation` | Direct dispatch to an operation outside the seven ROM identifiers. Monolith can reject this request earlier. |
| `DatabaseNotConfigured` | A DB operation requires an absolute `SPICENET_DB_ROOT`, and the setting is absent, blank or relative. |
| `InvalidQuery` | The text-kernel query has incompatible fields, names the wrong operation family, or selects `Variable`. The SDK also uses this code for invalid SPK queries. |
| `DatabaseUnavailable` | The configured registry directory is absent or unavailable, opening or reading the DB throws an I/O or access exception, or the SDK reports a registration I/O failure (`StorageUnavailable` with no member). |
| `InternalError` | An unexpected internal exception occurs during a module invocation. |

Within an accessible registry, `Missing` denotes an unregistered set or an absent member. A member read reported by the SDK as `StorageUnavailable` retains that code. `MissingVariable` denotes a required kernel variable or coefficient that is absent. Other typed SDK calculation and validation errors retain their codes.

## Build and installation

From the checkout, pack with SDK 11 and generate the AIKernel product catalog. The ZIP contains the exact DLL, ROM, notices, licenses and README from the NuGet. The base URL identifies the HTTPS directory where an operator will host the catalog and ZIP.

```sh
dotnet pack src/SPICE.NET.Capability -c Release -o dist
python packaging/capability/catalog.py dist/SPICE.NET.Capability.0.1.0.nupkg dist --base-url "$CATALOG_BASE_URL"
python "$AIKERNEL_TOOLS/scripts/sign_package_catalog.py" dist/catalog.json --repository "$REPOSITORY_ID" --public-key "$CATALOG_PUBLIC_KEY" --signing-key "$CATALOG_SIGNING_KEY_REF"
```

Use the signing script from AIKernel.Tools 0.4.0. Provision the repository ID and its approved public key in the operator's `AIKERNEL_CATALOG_TRUST_FILE`. Serve the ZIP, `catalog.json` and `catalog.json.sig.json` together. Set `AIKERNEL_VFS_ROOT` to an existing directory shared by `aik` and Monolith.

```sh
aik repo add "$REPOSITORY_ID" "$CATALOG_BASE_URL/catalog.json"
aik install "$REPOSITORY_ID/SPICE.NET.Capability:0.1.0"
aik mount "$INSTALLATION_ID" /spice
```

Use the `InstallationId` from the install receipt. In Monolith's config root, add the following grant to the array in `packages.policy.json`, using the approved release's lowercase SHA-256 values. The catalog builder prints both values. Match the ZIP hash against the signed catalog and the install receipt.

```json
[{"Mount":"/spice","PackageSha256":"<ZIP SHA-256>","Rom":"capability.rom.json","RomSha256":"<ROM SHA-256>","Permissions":["spice.calculate"]}]
```

Save this example as `request.json`.

```json
{"InvocationId":"example","CapabilityId":"spice.net","Operation":"spice.coordinates","Arguments":{"request":"{\"point\":{\"system\":\"Rectangular\",\"x\":3,\"y\":4,\"z\":0},\"target\":\"Latitudinal\"}"},"InputHash":null,"ReplayLogHash":null,"Metadata":{}}
```

```sh
dotnet "$MONOLITH/AIKernel.Monolith.dll" packages invoke /spice request.json --config-root="$CONFIG_ROOT" --vfs-root="$AIKERNEL_VFS_ROOT"
```

The expected result has radius 5. The installed Monolith MCP tool `package_invoke` uses the same mount, request and ROM operation identifiers. The module embeds the SDK sources to satisfy the host's single verified assembly contract. Use the standalone SPICE.NET SDK or CLI on the same numerical runtime to reproduce the enclosed Replay.
