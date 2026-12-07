"""Run against the Release CLI. Uses the Python standard library and the published Vallado fixtures."""
import base64
import copy
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
CLI = HERE.parents[1] / "src/SPICE.NET.Cli/bin/Release/net10.0/SPICE.NET.Cli.dll"
FIXTURE = HERE / "Fixtures/SGP4-VER.TLE"
SOURCE = "https://celestrak.org/publications/AIAA/2006-6753/"


def parse_cli_response(text):
    # The CLI can serialize binary64 negative zero as the JSON integer token -0.
    return json.loads(text, parse_int=lambda token: -0.0 if token == "-0" else int(token))


def invoke(command, *args, data=None, limit="4", expected=None):
    env = os.environ.copy()
    if limit is None:
        env.pop("SPICENET_MAX_PARALLELISM", None)
    else:
        env["SPICENET_MAX_PARALLELISM"] = limit
    run = subprocess.run(["dotnet", CLI, command, *args], input=json.dumps(data),
                         text=True, capture_output=True, encoding="utf-8", env=env)
    message = parse_cli_response(run.stdout)
    assert run.returncode == (2 if expected else 0) and message["ok"] == (expected is None), (message, run.stderr)
    if expected:
        assert message["error"] == expected and "results" not in message and "state" not in message, message
    return message


def state_bits(state):
    return [struct.pack(">d", state[vector][axis]).hex().upper()
            for vector in ("positionKm", "velocityKmPerSecond") for axis in "xyz"]


def register_fixture(work, store, sat):
    rows = FIXTURE.read_text(encoding="ascii").splitlines()
    index = next(i for i, line in enumerate(rows) if line.startswith("1 " + sat))
    raw = ("\n".join([rows[index][:69], rows[index + 1][:69]]) + "\n").encode("ascii")
    file = work / (sat + ".tle")
    file.write_bytes(raw)
    pin = dict(id="vallado-" + sat, version="verification", source=SOURCE, sha256=hashlib.sha256(raw).hexdigest())
    invoke("asset-register", store, pin["id"], pin["version"], SOURCE, pin["sha256"], "1024", file, "2026-12-03T00:00:00Z")
    return dict(pin=pin, validFromUtc="1990-01-01T00:00:00Z", validThroughUtc="2010-01-01T00:00:00Z")


def main():
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        store = work / "store"
        near = register_fixture(work, store, "00005")
        deep = register_fixture(work, store, "04632")
        requests = [dict(tle=pin, gravityModel=model, minutesSinceEpoch=t)
                    for pin in (near, deep) for model in ("Wgs72", "Wgs84") for t in (-720, 0, 720)]
        batch = dict(objects=requests, maxObjects=len(requests), maxDegreeOfParallelism=1)
        baseline = invoke("sgp4-batch", store, "1024", data=batch)["results"]
        assert [baseline[i]["provenance"]["branch"] for i in (0, 6)] == ["NearEarth", "DeepSpace"]
        for i in (0, 6):
            assert state_bits(baseline[i]["state"]) != state_bits(baseline[i + 3]["state"])
        for workers in (2, 4):
            batch["maxDegreeOfParallelism"] = workers
            actual = invoke("sgp4-batch", store, "1024", data=batch)["results"]
            for left, right in zip(baseline, actual, strict=True):
                assert state_bits(left["state"]) == state_bits(right["state"]) and left["replay"] == right["replay"]
        rejection = invoke("sgp4-batch", store, "1024", data=batch, limit="2", expected="ParallelismLimitExceeded")
        assert (rejection["ceiling"], rejection["requested"]) == (2, 4)
        production = dict(batch, maxDegreeOfParallelism=40)
        default_cap = invoke("sgp4-batch", store, "1024", data=production, limit=None, expected="ParallelismLimitExceeded")
        assert (default_cap["ceiling"], default_cap["requested"]) == (4, 40)
        invoke("sgp4-batch", store, "1024", data=dict(production, SPICENET_MAX_PARALLELISM=40), limit="2", expected="InvalidJson")
        configured = invoke("sgp4-batch", store, "1024", data=production, limit="40")["results"]
        for left, right in zip(baseline, configured, strict=True):
            assert state_bits(left["state"]) == state_bits(right["state"]) and left["replay"] == right["replay"]
        print("PASS  SGP4 CLI request 40: default cap 4 rejected it, a JSON cap was rejected, operator cap 40 reproduced all 12 serial results")
        bad_policy = invoke("sgp4-batch", store, "1024", data=batch, limit="broken", expected="InvalidHostParallelism")
        assert bad_policy["ceiling"] is None
        clipped = copy.deepcopy(batch)
        # Pin equality must retain source spelling and the original UTC offset, even after the first request warms the cache.
        clipped["objects"][1]["tle"] = copy.deepcopy(clipped["objects"][1]["tle"])
        clipped["objects"][1]["tle"]["validFromUtc"] = "1990-01-01T01:00:00+01:00"
        failure = invoke("sgp4-batch", store, "1024", data=clipped, expected="ObjectFailed")
        assert failure["failedIndex"] == 1 and failure["objectError"] == "InvalidTleCoverage"
        clipped = copy.deepcopy(batch)
        clipped["objects"][1]["tle"] = copy.deepcopy(clipped["objects"][1]["tle"])
        clipped["objects"][1]["tle"]["pin"]["source"] += "#different"
        failure = invoke("sgp4-batch", store, "1024", data=clipped, expected="ObjectFailed")
        assert failure["failedIndex"] == 1 and failure["objectError"] == "VersionConflict"
        print("PASS  SGP4 batch: a warmed cache still rejects non-UTC coverage and changed source fragment")
        clipped = copy.deepcopy(batch)
        clipped["objects"][0]["tle"]["validThroughUtc"] = "2000-01-01T00:00:00Z"
        failure = invoke("sgp4-batch", store, "1024", data=clipped, expected="ObjectFailed")
        assert failure["failedIndex"] == 0 and failure["objectError"] == "TleEpochOutsideCoverage"
        clipped = copy.deepcopy(batch)
        clipped["objects"][-1]["minutesSinceEpoch"] = 1e10
        failure = invoke("sgp4-batch", store, "1024", data=clipped, expected="ObjectFailed")
        assert failure["failedIndex"] == 11 and failure["objectError"] == "TleTargetOutsideCoverage"
        incomplete = copy.deepcopy(batch)
        del incomplete["objects"][0]["gravityModel"]
        invoke("sgp4-batch", store, "1024", data=incomplete, expected="InvalidJson")
        # Apply the same host restriction to two-body requests, including an empty batch.
        gm = b"398600.4418"
        gmfile = work / "gm.txt"
        gmfile.write_bytes(gm)
        gmargs = [store, "gm", "v1", SOURCE, hashlib.sha256(gm).hexdigest(), "128"]
        missing = work / "local-path-must-not-appear"
        unavailable = invoke("asset-register", *gmargs, missing, "2026-12-03T00:00:00Z", expected="SourceUnavailable")
        assert unavailable["category"] == "transport" and unavailable["causes"][0]["type"] == "FileNotFoundException"
        assert missing.name not in json.dumps(unavailable) and "hResult" in unavailable["causes"][0]
        invoke("asset-register", *gmargs, gmfile, "2026-12-03T00:00:00Z")
        orbit = dict(validFromTdbSeconds=0, validThroughTdbSeconds=10, maxDegreeOfParallelism=4, maxObjects=1, objects=[])
        invoke("orbit-batch", *gmargs, data=orbit, limit="2", expected="ParallelismLimitExceeded")
        orbit["maxDegreeOfParallelism"] = 2
        invoke("orbit-batch", *gmargs, data=orbit, limit="2")
        # The temporary store is destroyed before replay.
    for original in baseline:
        record = original["replay"]
        replay = invoke("sgp4-replay", data=record)
        bits = state_bits(replay["state"])
        assert bits == state_bits(original["state"])
        assert bits == [record[key][axis] for key in ("positionBits", "velocityBits") for axis in "xyz"]
    tamper = copy.deepcopy(baseline[0]["replay"])
    tamper["positionBits"]["x"] = "1111111111111111"
    invoke("sgp4-replay", data=tamper, expected="ReplayOutputMismatch")
    tamper = copy.deepcopy(baseline[0]["replay"])
    tamper["content"] = base64.b64encode(b"altered").decode("ascii")
    invoke("sgp4-replay", data=tamper, expected="HashMismatch")
    print("PASS  SGP4 CLI: 12 evaluations, WGS-72/84, near/deep and negative/zero/positive time; 1/2/4 workers, 0 differing state bits")
    print("PASS  SGP4 standalone replay: 12/12 after store removal; expected bits and embedded bytes tamper rejected")
    print("PASS  two-body and SGP4 CLI host cap 2 refused request 4; invalid host configuration and TLE coverage returned no states")


if __name__ == "__main__":
    main()
