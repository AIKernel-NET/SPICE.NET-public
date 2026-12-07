"""Exercise archive byte/asset limits and output-witness semantics against the Release CLI."""
import copy
import json
import os
import subprocess
import tempfile
from pathlib import Path

from sgp4_cli_smoke import CLI, HERE, register_fixture


def call(name, *args, record=None, wire=None, limit=None, assets=None, expect=None):
    env = os.environ.copy()
    for key, value in (("SPICENET_MAX_REPLAY_BYTES", limit), ("SPICENET_MAX_REPLAY_ASSET_BYTES", assets)):
        env.pop(key, None)
        if value is not None:
            env[key] = str(value)
    data = wire if wire is not None else json.dumps(record, separators=(",", ":")).encode("utf-8")
    run = subprocess.run(["dotnet", CLI, name, *args], input=data, env=env, capture_output=True)
    result = json.loads(run.stdout)
    assert run.returncode == (2 if expect else 0) and result["ok"] == (expect is None), result
    if expect:
        assert result["error"] == expect and not {"result", "value", "replay", "provenance"}.intersection(result), result
    return result


def main():
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        store = work / "store"
        payload = HERE / "Fixtures/naif0012.tls"
        size = payload.stat().st_size
        source = "https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls"
        sha = "678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B"
        pin = [store, "lsk", "v1", source, sha, str(size)]
        call("asset-register", *pin, payload, "2026-12-03T00:00:00Z")
        request = dict(input=dict(scale="Utc", nanoseconds=None,
                                  utc=dict(date="2017-01-01", hour=12, minute=0, second=0, nanosecond=0)),
                       target="Tt", maxIterations=8)
        saved_time = call("time-convert", *pin, "1972-01-01", "2017-12-31", record=request)["replay"]
        asset = dict(pin=dict(id="lsk", version="v1", source=source, sha256=sha),
                     validFromUtc="2016-01-01T00:00:00Z", validThroughUtc="2018-01-01T00:00:00Z")
        manifest = dict(id="test-set", version="v1", members=[dict(role=r, **asset) for r in ("lsk", "copy")])
        registered = call("db-register", store, str(size), record=manifest)["registration"]
        selection = dict(id="test-set", version="v1", targetUtc="2017-01-01T12:00:00Z", setSha256=registered["setSha256"])
        saved_db = call("db-load", store, str(size), record=selection)["replay"]
        tle = register_fixture(work, store, "00005")
        sample = dict(tle=tle, gravityModel="Wgs72", minutesSinceEpoch=0)
        sgp4 = call("sgp4-batch", store, "1024", record=dict(maxDegreeOfParallelism=1, maxObjects=1, objects=[sample]))
        saved_sgp4 = sgp4["results"][0]["replay"]

    # Whitespace is included in the byte ceiling. The same valid archive succeeds exactly at the limit.
    ordinary = json.dumps(saved_time, separators=(",", ":")).encode("utf-8")
    large = ordinary + b" " * (75000 - len(ordinary))
    verified = call("time-replay", wire=large, limit=len(large), assets=size)
    assert verified["matchesRecordedOutput"] is True and verified["verifiedOriginalOutput"] is True
    call("time-replay", wire=large, limit=len(large) - 1, expect="ReplayInputLimitExceeded")
    call("time-replay", record=saved_time, assets=size - 1, expect="ReplayAssetLimitExceeded")
    declared = dict(saved_time, maxAssetBytes=2_000_000_000)
    call("time-replay", record=declared, expect="ReplayAssetLimitExceeded")
    call("time-replay", record=saved_time, limit="bad", expect="InvalidHostReplayPolicy")
    call("frame-replay", record={"maxAssetBytes": 123456}, assets=123455, expect="ReplayAssetLimitExceeded")
    print("PASS  75000-byte standalone replay at wire limit, one byte over rejected; invalid host setting and untrusted archive-declared limits rejected")

    assert call("db-replay", record=saved_db, assets=2 * size)["matchesRecordedOutput"] is True
    call("db-replay", record=saved_db, assets=2 * size - 1, expect="ReplayAssetLimitExceeded")
    oversized = dict(saved_db, payloads=[""] * 257)
    call("db-replay", record=oversized, expect="ReplayMemberLimitExceeded")
    call("db-calculation-replay", record={"set": {"payloads": [""] * 257}},
         expect="ReplayMemberLimitExceeded")
    print("PASS  DB replay enforces decoded aggregate across two payloads; DB member arrays rejected before binding at 257")

    assert call("sgp4-replay", record=saved_sgp4)["matchesRecordedOutput"] is True
    call("sgp4-replay", record=dict(saved_sgp4, schemaVersion=99), expect="InvalidRecord")
    call("sgp4-replay", record=dict(saved_sgp4, numericRuntime="other"), expect="ReplayEnvironmentMismatch")
    missing = copy.copy(saved_sgp4)
    del missing["minutesSinceEpoch"]
    call("sgp4-replay", record=missing, expect="InvalidJson")
    restated = copy.deepcopy(saved_sgp4)
    restated["tle"]["pin"]["id"] = "same-bytes-new-label"
    assert call("sgp4-replay", record=restated)["matchesRecordedOutput"] is True
    print("PASS  SGP4 unknown schema, missing elapsed time and runtime mismatch distinguished; matching recorded values do not authenticate source labels")


if __name__ == "__main__":
    main()
