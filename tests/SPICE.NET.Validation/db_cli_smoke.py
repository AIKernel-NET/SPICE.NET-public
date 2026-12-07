"""Exercise the Release CLI with local, pinned originals, then replay after removing the entire store."""
import copy
import hashlib
import json
import math
from pathlib import Path
import struct
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
CLI = HERE.parents[1] / "src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll"
LIMIT = "65536"
RECEIVED = "2026-12-03T00:00:00Z"


def command(name, *args, data=None, error=None):
    run = subprocess.run(["dotnet", CLI, name, *args], input=json.dumps(data), capture_output=True,
                         text=True, encoding="utf-8", check=False)
    reply = json.loads(run.stdout)
    assert reply["command"] == name and reply["ok"] == (error is None), (name, run.returncode, reply)
    assert run.returncode == (2 if error else 0), (run.returncode, reply, run.stderr)
    if error:
        assert reply["error"] == error and not {"result", "replay", "provenance", "registration"}.intersection(reply), reply
    return reply


def pin_member(store, role, path, source, digest, start, end, name=None, version="verification"):
    asset_id = name or path.stem
    pin = dict(id=asset_id, version=version, source=source, sha256=digest)
    registered = command("asset-register", store, asset_id, version, source, digest, LIMIT, path, RECEIVED)
    assert registered["registration"]["pin"]["sha256"].upper() == digest.upper()
    return dict(role=role, pin=pin, validFromUtc=start, validThroughUtc=end)


def register(store, set_id, members, target_utc):
    manifest = dict(id=set_id, version="v1", members=members)
    receipt = command("db-register", store, LIMIT, data=manifest)["registration"]
    assert command("db-fetch", store, LIMIT, data=manifest)["registration"] == receipt
    request = dict(id=set_id, version="v1", setSha256=receipt["setSha256"], targetUtc=target_utc)
    loaded = command("db-load", store, LIMIT, data=request)
    assert loaded["provenance"] == receipt
    return request, loaded["replay"]


def bits(vector):
    return [struct.pack(">d", vector[k]) for k in "xyz"]


def main():
    saved_calculations = {}
    saved_loads = []
    with tempfile.TemporaryDirectory(prefix="spice-db-cli-") as directory:
        work = Path(directory)
        store = work / "store"
        fixtures = HERE / "Fixtures"
        lsk = pin_member(store, "lsk", fixtures / "naif0012.tls",
                         "https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls",
                         "678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B",
                         "1972-01-01T00:00:00Z", "2025-12-31T00:00:00Z", "NAIF-LSK", "naif0012")
        request, replay = register(store, "time", [lsk], "2000-01-01T12:00:00Z")
        saved_loads.append(replay)
        time = command("db-time", store, LIMIT, data=dict(request, target="Tt", maxIterations=8))
        assert time["result"]["time"]["scale"] == "Tt" and time["result"]["time"]["nanoseconds"] == "64184000000", time
        saved_calculations["time"] = time
        expired = dict(request, targetUtc="2026-01-01T00:00:00Z")
        reason = command("db-load", store, LIMIT, data=expired, error="OutsideCoverage")
        assert "NAIF-LSK" in reason["detail"] and "2025-12-31" in reason["detail"], reason
        command("db-time", store, LIMIT, data=dict(expired, target="Tt", maxIterations=8), error="OutsideCoverage")
        for invalid in ("2000-01-01T12:00:00.00000001Z", "2000-01-01T12:00:00"):
            command("db-load", store, LIMIT, data=dict(request, targetUtc=invalid), error="InvalidJson")

        eop = pin_member(store, "eop", fixtures / "finals2000A-selected.all",
                         "https://maia.usno.navy.mil/ser7/finals2000A.all",
                         "A9DE4D1ABCF20E7A125A5681FB473415046639681C01DEEBFE2703257978B8EC",
                         "2004-04-06T00:00:00Z", "2004-04-07T00:00:00Z", "IERS-A", "selected-20261203")
        nutation = pin_member(store, "nutation", fixtures / "iers-1996-tab5.1.txt",
                              "https://raw.githubusercontent.com/CS-SI/Orekit/51ff800771e25879c30e65d19af05c88f0f90fc4/src/main/resources/assets/org/orekit/IERS-conventions/1996/tab5.1.txt",
                              "584C2FD400A65495C49C396B62D6C80199564219E11A72F94B2DB41B1199632C",
                              "2000-01-01T00:00:00Z", "2010-01-01T00:00:00Z", "IERS-1996-table-5.1", "Orekit-13.0-51ff8007")
        request, replay = register(store, "frame", [eop, lsk, nutation], "2004-04-06T07:51:28.386Z")
        saved_loads.append(replay)
        frame = command("db-frame", store, LIMIT, data={**request, "from": "J2000", "to": "Wgs84Ecef",
                        "positionKm": dict(x=5102.5096, y=6123.01152, z=6378.1363)})
        position = frame["result"]["positionKm"]
        published = [-1033.47973102366, 7901.2951932900287, 6380.356641095992]
        assert max(abs(position[k] - ref) for k, ref in zip("xyz", published)) < 1e-8, position
        saved_calculations["frame"] = frame

        stale_path = work / "missing-2017.tls"
        original = (fixtures / "naif0012.tls").read_bytes()
        assert b"37,   @2017-JAN-1" in original
        stale = original.replace(b"37,   @2017-JAN-1", b"")
        stale_path.write_bytes(stale)
        stale_pin = pin_member(store, "lsk", stale_path, "https://example.org/db-test/stale-lsk",
                               hashlib.sha256(stale).hexdigest(), lsk["validFromUtc"], lsk["validThroughUtc"])
        leap_eop = dict(eop, validFromUtc="2016-12-31T00:00:00Z", validThroughUtc="2017-01-02T00:00:00Z")
        request, _ = register(store, "stale-lsk-eop", [stale_pin, leap_eop], "2016-12-31T12:00:00Z")
        rejected = command("db-frame", store, LIMIT, data={**request, "from": "Teme", "to": "Wgs84Ecef",
                           "positionKm": dict(x=6378.137, y=0, z=0)}, error="Terrestrial/InconsistentAssetSet")
        assert "missing-2017" in rejected["detail"] and "IERS-A" in rejected["detail"], rejected

        tle_text = (fixtures / "SGP4-VER.TLE").read_text(encoding="ascii").splitlines()
        rows = [row[:69] for row in tle_text if row.startswith(("1 00005", "2 00005"))]
        assert len(rows) == 2
        tle_path = work / "vanguard.tle"
        tle_path.write_bytes(("\n".join(rows) + "\n").encode("ascii"))
        tle = pin_member(store, "tle", tle_path, "https://celestrak.org/publications/AIAA/2006-6753/",
                         "FC7914D7338116083B25BEF90B3C0A6B20345BBB2C76993B84891857FC653419",
                         "2000-06-27T00:00:00Z", "2000-06-29T00:00:00Z")
        request, replay = register(store, "sgp4", [tle], "2000-06-27T18:50:19.733568Z")
        saved_loads.append(replay)
        sgp = command("db-sgp4", store, LIMIT, data=dict(request, gravityModel="Wgs72"))
        state = sgp["result"]["state"]
        published = [7022.46529266, -1400.08296755, 0.03995155]
        assert max(abs(state["positionKm"][k] - ref) for k, ref in zip("xyz", published)) < 1e-6, state
        saved_calculations["sgp4"] = sgp

        raw_gm = b"398600.4418"
        gm_path = work / "gm.txt"
        gm_path.write_bytes(raw_gm)
        gm = pin_member(store, "gm", gm_path, "https://example.org/db-test/gm", hashlib.sha256(raw_gm).hexdigest(),
                        "2000-01-01T00:00:00Z", "2000-01-03T00:00:00Z")
        request, replay = register(store, "orbit", [gm, lsk], "2000-01-02T00:00:00Z")
        saved_loads.append(replay)
        elements = dict(semiMajorAxisKm=8000, eccentricity=0, inclinationRad=0, ascendingNodeRad=0,
                        argumentOfPeriapsisRad=0, meanAnomalyRad=0)
        orbit = command("db-orbit", store, LIMIT, data=dict(request, epochUtc=request["targetUtc"],
                        elements=elements, settings=dict(anomalyToleranceRad=1e-12, maxIterations=64)))
        state = orbit["result"]["state"]
        assert state["positionKm"] == dict(x=8000, y=0, z=0), state
        assert abs(state["velocityKmPerSecond"]["y"] - math.sqrt(398600.4418 / 8000)) < 1e-12, state
        command("db-orbit", store, LIMIT, data=dict(request, epochUtc="1999-12-31T23:59:59Z",
                elements=elements, settings=dict(anomalyToleranceRad=1e-12, maxIterations=64)), error="OutsideCoverage")
        saved_calculations["orbit"] = orbit
    # The directory including the store and temporary source TLE/GM no longer exists.
    assert not store.exists()
    for replay in saved_loads:
        rebuilt = command("db-replay", data=replay)
        assert rebuilt["verifiedOriginalOutput"] and rebuilt["provenance"] == replay["registration"]
    for kind, original in saved_calculations.items():
        rebuilt = command("db-calculation-replay", data=original["replay"])
        assert original["result"] == rebuilt["result"], (kind, rebuilt)
        assert original["provenance"] == rebuilt["provenance"], (kind, rebuilt)
        if kind in ("orbit", "sgp4"):
            for vector in ("positionKm", "velocityKmPerSecond"):
                assert bits(original["result"]["state"][vector]) == bits(rebuilt["result"]["state"][vector])
        elif kind == "frame":
            assert bits(original["result"]["positionKm"]) == bits(rebuilt["result"]["positionKm"])
    bad = copy.deepcopy(saved_loads[0])
    bad["outputSha256"] = "0" * 64
    command("db-replay", data=bad, error="ReplayOutputMismatch")
    bad = copy.deepcopy(saved_calculations["sgp4"]["replay"])
    bad["expected"]["statePositionKm"]["x"] = "0000000000000000"
    command("db-calculation-replay", data=bad, error="ReplayOutputMismatch")
    bad = copy.deepcopy(saved_calculations["frame"]["replay"])
    coefficient = bad["expected"]["frameAssetSet"]["precession"]
    assert coefficient["id"] == "IAU-1976" and len(coefficient["sha256"]) == 64
    coefficient["sha256"] = "0" * 64
    command("db-calculation-replay", data=bad, error="ReplayOutputMismatch")
    print("PASS  DB CLI: four asset sets, UTC noon -> TT 64.184 s; frame position vs SOFA; Vanguard position vs Vallado; circular two-body state vs analytical result")
    print("PASS  DB CLI: out-of-period load and calculation refused with asset and interval; four loads and four calculations replayed after deleting store; expected digest tamper rejected")
    print("PASS  DB frame: hash-valid stale LSK and observed EOP refused for 2016-12-31; both assets named, no position returned")


if __name__ == "__main__":
    main()
