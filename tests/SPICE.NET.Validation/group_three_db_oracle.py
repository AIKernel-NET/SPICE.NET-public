"""Register pinned external assets, then exercise public CLI requests and record-only Replay."""
from copy import deepcopy
import hashlib
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory

import spiceypy as sp
from sgp4_cli_smoke import invoke, state_bits

MAX_BYTES = str(64 * 1024 * 1024)


def register(store, asset):
    pin = asset["pin"]
    path = Path(asset["path"])
    assert hashlib.sha256(path.read_bytes()).hexdigest().upper() == pin["sha256"].upper()
    invoke("asset-register", store, pin["id"], pin["version"], pin["source"], pin["sha256"],
           MAX_BYTES, path, "2026-12-07T00:00:00Z")
    return dict(role=asset["role"], pin=pin, validFromUtc="1990-01-01T00:00:00Z", validThroughUtc="2030-01-01T00:00:00Z")


def select(store, label, members, utc):
    result = invoke("db-register", store, MAX_BYTES, data=dict(id=label, version="1", members=members))
    digest = result["registration"]["setSha256"]
    print(label, digest, flush=True)
    return dict(id=label, version="1", setSha256=digest, targetUtc=utc)


def orientation(store, asset, member):
    selection = select(store, "pck-iau", [member], "2000-01-01T12:00:00Z")
    sp.furnsh(asset["path"])
    try:
        for op in ("J2000ToIau", "IauToJ2000"):
            query = dict(operation=op, body=301, number=123456791.123)
            request = dict(selection, selection=dict(roles=["pck"]), query=query)
            answer = invoke("db-text-kernel", store, MAX_BYTES, data=request)
            matrix = sp.tipbod("J2000", 301, query["number"])
            expected = (matrix if op == "J2000ToIau" else matrix.T).ravel()
            assert max(abs(a-b) for a, b in zip(answer["value"]["numbers"], expected, strict=True)) <= 1e-12
            record = answer["replay"]
            assert record["schemaVersion"] == 5 and record["algorithmVersion"] == "meridian-iau-rotation/2"
            assert invoke("text-kernel-replay", data=record)["value"] == answer["value"]
            forged = deepcopy(record)
            forged["schemaVersion"] = 3
            invoke("text-kernel-replay", data=forged, expected="InvalidReplay")
        request["query"]["body"] = -123456
        invoke("db-text-kernel", store, MAX_BYTES, data=request, expected="MissingVariable")
    finally:
        sp.kclear()


def states(store, asset, members):
    target, observer, frame, utc = asset["query"]
    selection = select(store, "spk-" + asset["label"], members, utc)
    # The three new types pass through the registered SPK + LSK path.
    query = dict(targetNaifId=target, observerNaifId=observer, frameNaifId=frame)
    if asset.get("unsupported"):
        invoke("db-spk", store, MAX_BYTES, data=dict(selection, **query), expected="Spk/UnsupportedSpkType")
        options = dict(engine="Cspice", dispatch="Direct", maxDegreeOfParallelism=1, chunkSize=1)
        request = dict(selection, samples=[dict(query, epochUtc=utc)], engineOptions=options)
        invoke("db-spk-batch", store, MAX_BYTES, data=request, expected="Spk/UnsupportedSpkType")
        return
    modes = ("NONE", "LT", "LT+S", "CN", "CN+S") if asset["label"] == "21" else ("NONE",)
    for mode in modes:
        single = invoke("db-spk", store, MAX_BYTES, data=dict(selection, **query, correction=mode))
        state = single["result"]["state"]
        record = single["replay"]
        assert record["schemaVersion"] == 4 and record["request"]["spk"]["correction"] == mode
        assert single["result"]["algorithmVersion"] == f"meridian-spk-reception/2/{mode}"
        repeated = invoke("db-calculation-replay", data=record)
        assert repeated["matchesRecordedOutput"] and state_bits(repeated["result"]["state"]) == state_bits(state)
        if asset["label"] == "21":
            bad = deepcopy(record)
            bad["request"]["spk"]["correction"] = "LT+S" if mode == "LT" else "LT"
            invoke("db-calculation-replay", data=bad, expected="ReplayOutputMismatch")
            bad["schemaVersion"] = 2
            invoke("db-calculation-replay", data=bad, expected="InvalidCalculationReplay")
            for engine in ("Meridian", "Cspice"):
                options = dict(engine=engine, dispatch="Direct", maxDegreeOfParallelism=1, chunkSize=1)
                request = dict(selection, samples=[dict(query, epochUtc=utc)], engineOptions=options, correction=mode)
                batch = invoke("db-spk-batch", store, MAX_BYTES, data=request)
                replay = batch["replay"]
                assert replay["schemaVersion"] == 4 and batch["result"]["algorithmVersion"] == f"spk-reception-batch/2/{mode}"
                assert replay["request"]["spkBatch"]["correction"] == mode
                assert invoke("db-calculation-replay", data=replay)["matchesRecordedOutput"]
                series = batch["result"]["spkSeries"]["states"][0]
                for v in ("positionKm", "velocityKmPerSecond"):
                    for axis in "xyz":
                        a, b = series[v][axis], state[v][axis]
                        assert abs(a-b) <= 1e-9 * max(abs(a), abs(b)), (mode, engine, a, b)


def moving_observer(store, members):
    utc = "2000-01-01T12:00:00Z"
    selection = select(store, "spk-de440s", members, utc)
    query = dict(targetNaifId=301, observerNaifId=399, frameNaifId=1)
    native = {}
    for mode in ("LT", "LT+S", "CN", "CN+S"):
        state = invoke("db-spk", store, MAX_BYTES, data=dict(selection, **query, correction=mode))["result"]["state"]
        options = dict(engine="Cspice", dispatch="Direct", maxDegreeOfParallelism=1, chunkSize=1)
        request = dict(selection, samples=[dict(query, epochUtc=utc)], engineOptions=options, correction=mode)
        native[mode] = invoke("db-spk-batch", store, MAX_BYTES, data=request)["result"]["spkSeries"]["states"][0]
        errors = []
        for vector in ("positionKm", "velocityKmPerSecond"):
            for axis in "xyz":
                a, b = state[vector][axis], native[mode][vector][axis]
                errors.append(abs(a-b) / max(abs(a), abs(b)) if a != b else 0.)
        assert max(errors) < 1e-12, (mode, errors)
        print("Earth observer, Moon target", mode, max(errors), flush=True)
    for simple, stellar in (("LT", "LT+S"), ("CN", "CN+S")):
        for vector in ("positionKm", "velocityKmPerSecond"):
            assert native[simple][vector] != native[stellar][vector]
    invalid = dict(query, frameNaifId=17)
    invoke("db-spk", store, MAX_BYTES, data=dict(selection, **invalid, correction="LT"), expected="InvalidQuery")
    invoke("db-spk-batch", store, MAX_BYTES, data=dict(request, samples=[dict(invalid, epochUtc=utc)]),
           expected="InvalidQuery")
    invoke("db-spk", store, MAX_BYTES, data=dict(selection, **query, correction="BAD"), expected="InvalidQuery")
    invoke("db-spk-batch", store, MAX_BYTES, data=dict(request, correction="BAD"), expected="InvalidQuery")


def moving_kernel(path, mixed):
    handle = sp.spkopn(str(path), "frame independence", 0)
    try:
        for body, name, coefficients in (
                (90001, "target", [400000, -2500, 18000, 1500, 82000, -3000]),
                (90003, "observer", [7000, 3000, 4000, 6000, 20000, 2500])):
            sp.spkw02(handle, body, 0, "ECLIPJ2000", -1000, 1000, name, 2000, 1, 1, coefficients, -1000)
        sp.spkw02(handle, 90005, 0, "ECLIPJ2000", -1000, 1000, "static", 2000, 1, 0, [1, 2, 3], -1000)
        if mixed:
            sp.spkw09(handle, 90002, 0, "J2000", -1000, 1000, "unrelated", 1, 2,
                      [[10, 11, 12, 13, 14, 15], [20, 21, 22, 23, 24, 25]], [-1000, 1000])
    finally:
        sp.spkcls(handle)


def mixed_files(work, store, lsk, source, leap_kernel):
    utc = "2000-01-01T12:00:00Z"
    rows = []
    for mixed in (False, True):
        path = work / ("mixed.bsp" if mixed else "isolated.bsp")
        moving_kernel(path, mixed)
        pin = dict(id="validation/" + path.stem, version="1", source=source, sha256=hashlib.sha256(path.read_bytes()).hexdigest())
        member = register(store, dict(path=path, role="spk", pin=pin))
        selection = select(store, path.stem, [member, lsk], utc)
        sample = dict(targetNaifId=90001, observerNaifId=90003, frameNaifId=1, epochUtc=utc)
        static = dict(sample, targetNaifId=90005, observerNaifId=0)
        route = dict(engine="Cspice", dispatch="Direct", maxDegreeOfParallelism=1, chunkSize=1)
        states = []
        sp.furnsh([str(path), str(leap_kernel)])
        try:
            et = sp.str2et(utc.removesuffix("Z"))
            for mode in ("NONE", "LT", "LT+S", "CN", "CN+S"):
                answer = invoke("db-spk-batch", store, MAX_BYTES,
                                data=dict(selection, samples=[static, sample], engineOptions=route, correction=mode))
                batch = answer["result"]["spkSeries"]["states"]
                states.append([state_bits(state) for state in batch])
                expected, _ = sp.spkez(90001, et, "J2000", mode, 90003)
                actual = [batch[1][vector][axis] for vector in ("positionKm", "velocityKmPerSecond") for axis in "xyz"]
                assert all(abs(a-b) <= 1e-12 * max(1, abs(b)) for a, b in zip(actual, expected, strict=True))
                assert invoke("db-calculation-replay", data=answer["replay"])["matchesRecordedOutput"]
            for i, j in ((0, 4), (1, 2), (3, 4)):
                assert states[i][1][:3] != states[j][1][:3] and states[i][1][3:] != states[j][1][3:]
        finally:
            sp.kclear()
        if mixed:
            invoke("db-spk-batch", store, MAX_BYTES, data=dict(selection, samples=[dict(sample, targetNaifId=90002)], engineOptions=route),
                   expected="Spk/UnsupportedSpkType")
        rows.append(states)
    assert rows[0] == rows[1]


def main(config):
    with TemporaryDirectory() as directory:
        store = Path(directory) / "store"
        assets = json.loads(Path(config).read_text(encoding="utf-8"))
        members = {a["label"]: register(store, a) for a in assets}
        for asset in assets:
            label = asset["label"]
            if asset["role"] == "pck":
                orientation(store, asset, members[label])
            if asset["role"] == "spk":
                if label == "de440s":
                    moving_observer(store, [members[label], members["lsk"]])
                else:
                    states(store, asset, [members[label], members["lsk"]])
        # Synthetic fixtures are registered separately from the real mission assets.
        leap_kernel = next(asset["path"] for asset in assets if asset["label"] == "lsk")
        mixed_files(Path(directory), store, members["lsk"], "https://example.invalid/fixtures/mixed-frames", leap_kernel)
    print("Registered asset sets, moving observers, mixed frames, typed refusals and record-only checks passed.")


if __name__ == "__main__":
    assert sp.tkvrsn("TOOLKIT") == "CSPICE_N0067"
    if sys.argv[1] == "--native-reception-benchmark":
        from group_three_spk_oracle import VALIDATION
        with TemporaryDirectory() as directory:
            path = Path(directory) / "moving.bsp"
            moving_kernel(path, True)
            subprocess.run(["dotnet", VALIDATION, sys.argv[1], path, *sys.argv[2:]], check=True)
    else:
        main(sys.argv[1])
