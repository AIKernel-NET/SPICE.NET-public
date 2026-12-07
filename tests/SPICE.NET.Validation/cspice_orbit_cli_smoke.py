"""Check orbit replay with an issuing N0067 library and, optionally, a second N0067 build."""
import copy
import hashlib
import math
import os
from pathlib import Path
import sys
import tempfile
from unittest.mock import patch

from sgp4_cli_smoke import invoke, state_bits


def main(library, other_library=None):
    library = Path(library).resolve(strict=True)
    identity = dict(toolkitVersion="CSPICE_N0067", librarySha256=hashlib.sha256(library.read_bytes()).hexdigest().upper())
    source = "https://example.org/earth-gm-test"
    raw = b"398600.4418"
    circle = dict(elements=dict(semiMajorAxisKm=7000, eccentricity=0, inclinationRad=0, ascendingNodeRad=0,
                                argumentOfPeriapsisRad=0, meanAnomalyRad=0, epochTdbSeconds=0),
                  targetTdbSeconds=0, settings=dict(anomalyToleranceRad=1e-12, maxIterations=64))
    elliptic = dict(circle, targetTdbSeconds=3600, elements=dict(circle["elements"], eccentricity=0.42,
                    semiMajorAxisKm=12000, inclinationRad=0.5, ascendingNodeRad=0.1, argumentOfPeriapsisRad=0.3))
    route = dict(engine="Cspice", dispatch="Direct", maxDegreeOfParallelism=1, chunkSize=1, failurePolicy="StrictFailClosed")
    batch = dict(validFromTdbSeconds=-86400, validThroughTdbSeconds=86400, maxDegreeOfParallelism=1, maxObjects=2,
                 objects=[circle, elliptic], engineOptions=route)
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        gm = work / "gm.txt"
        gm.write_bytes(raw)
        pin = [work / "store", "gm", "v1", source, hashlib.sha256(raw).hexdigest(), "128"]
        invoke("asset-register", *pin, gm, "2026-12-05T00:00:00Z")
        os.environ.pop("SPICENET_CSPICE_LIBRARY", None)
        invoke("orbit-batch", *pin, data=batch, expected="CspiceLibraryNotFound")
        for engine in ("Meridian", "Geodesic"):
            managed = invoke("orbit-batch", *pin, data=dict(batch, engineOptions=dict(route, engine=engine)))
            assert "cspice" not in managed["provenance"] and managed["results"][0]["replay"]["schemaVersion"] == 2
        os.environ["SPICENET_CSPICE_LIBRARY"] = str(library)
        gm4 = work / "gm4.txt"
        gm4.write_bytes(b"4")
        small_pin = [work / "store", "gm4", "v1", source, hashlib.sha256(b"4").hexdigest(), "128"]
        invoke("asset-register", *small_pin, gm4, "2026-12-05T00:00:00Z")
        limits = (55, 100)
        boundary = [dict(circle, elements=dict(circle["elements"], semiMajorAxisKm=4, eccentricity=0.1, meanAnomalyRad=1.7),
                         settings=dict(anomalyToleranceRad=1.0884224537546272e-14, maxIterations=n)) for n in limits]
        first, second = invoke("orbit-batch", *small_pin, data=dict(batch, objects=boundary))["results"]
        assert state_bits(first["state"]) == state_bits(second["state"]) and first["diagnostics"] == second["diagnostics"]
        assert first["diagnostics"]["iterations"] <= limits[0]
        for budget, cause in ((50, "IterationBudgetExhausted"), (1000, "NumericalResolutionStall")):
            settings = dict(anomalyToleranceRad=1.02e-14, maxIterations=budget)
            rejected = invoke("orbit-batch", *small_pin, data=dict(batch, objects=[dict(boundary[0], settings=settings)]),
                              expected="ObjectFailed")
            assert rejected["objectError"] == "IterationLimit" and rejected["iterationLimitCause"] == cause
            replay_input = dict(first["replay"], **settings)
            assert invoke("orbit-replay", data=replay_input, expected="IterationLimit")["detail"] == cause
            assert invoke("orbit-replay", *small_pin, "-86400", "86400", data=replay_input,
                          expected="IterationLimit")["detail"] == cause
        native = invoke("orbit-batch", *pin, data=batch)
        assert native["provenance"]["cspice"] == identity and native["provenance"]["fallbackCount"] == 0
        results = native["results"]
        p, v = (results[0]["state"][field] for field in ("positionKm", "velocityKmPerSecond"))
        assert math.dist([p[k] for k in "xyz"], [7000, 0, 0]) < 1e-10
        assert math.dist([v[k] for k in "xyz"], [0, math.sqrt(398600.4418/7000), 0]) < 1e-12
        for result in results:
            record = result["replay"]
            assert record["schemaVersion"] == 3 and record["cspice"] == identity
            assert result["diagnostics"]["iterations"] <= record["maxIterations"]
            replay = invoke("orbit-replay", *pin, "-86400", "86400", data=record)
            assert replay["matchesRecordedOutput"] and state_bits(result["state"]) == state_bits(replay["state"])
        invalid_library = work / "invalid.dll"
        invalid_library.write_bytes(b"not a native shared library")
        record = results[0]["replay"]
        with patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(work / "absent.dll")}):
            invoke("orbit-replay", data=record, expected="CspiceLibraryNotFound")
            invoke("orbit-replay", *pin, "-86400", "86400", data=record, expected="CspiceLibraryNotFound")
        with patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(invalid_library)}):
            invoke("orbit-batch", *pin, data=batch, expected="CspiceLibraryLoadFailed")
            invoke("orbit-replay", data=record, expected="ReplayEnvironmentMismatch")
            invoke("orbit-replay", *pin, "-86400", "86400", data=record, expected="ReplayEnvironmentMismatch")
        if other_library is not None:
            with patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(Path(other_library).resolve(strict=True))}):
                other = invoke("orbit-batch", *pin, data=batch)["provenance"]["cspice"]
                assert other["toolkitVersion"] == identity["toolkitVersion"] and other != identity
                invoke("orbit-replay", data=record, expected="ReplayEnvironmentMismatch")
                invoke("orbit-replay", *pin, "-86400", "86400", data=record, expected="ReplayEnvironmentMismatch")
        for vector, field in (("positionKm", "estimatedPositionErrorKm"), ("velocityKmPerSecond", "estimatedVelocityErrorKmPerSecond")):
            n, m = results[1], managed["results"][1]
            delta = math.dist([n["state"][vector][k] for k in "xyz"], [m["state"][vector][k] for k in "xyz"])
            assert delta <= n["diagnostics"][field] + m["diagnostics"][field]
    for result in results:
        replay = invoke("orbit-replay", data=result["replay"])
        assert replay["matchesRecordedOutput"] and state_bits(result["state"]) == state_bits(replay["state"])
    record = results[1]["replay"]
    changed = copy.deepcopy(record)
    changed["cspice"]["librarySha256"] = "0" * 64
    invoke("orbit-replay", data=changed, expected="ReplayEnvironmentMismatch")
    invoke("orbit-replay", data=dict(record, schemaVersion=2), expected="InvalidRecord")
    os.environ.pop("SPICENET_CSPICE_LIBRARY")
    invoke("orbit-replay", data=record, expected="CspiceLibraryNotFound")
    print("PASS orbit CLI: three routes, analytic circle, inclined ellipse, pinned archive and store replay, rejected substitutions")


if __name__ == "__main__":
    main(*sys.argv[1:])
