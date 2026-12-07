"""Exercise planetary DB operations and both named two-body batch routes through the published CLI."""
import copy
import hashlib
import json
import os
import struct
import tempfile
from pathlib import Path
from unittest.mock import patch

from db_cli_smoke import HERE, LIMIT, bits, command, pin_member, register


def linear_spk():
    # One Type 2 Moon/Earth J2000 record. T0 and T1 are sufficient for p=(10+u,20+2u,30+3u).
    data = bytearray(4096)
    data[:8] = b"DAF/SPK "
    data[88:96] = b"LTL-IEEE"
    struct.pack_into("<ii", data, 8, 2, 6)
    struct.pack_into("<iii", data, 76, 2, 2, 397)
    struct.pack_into("<3d2d6i", data, 1024, 0, 0, 1, -8, 8, 301, 399, 1, 2, 385, 396)
    data[2048:2056] = b"MoonTest"
    struct.pack_into("<12d", data, 3072, 0, 8, 10, 1, 20, 2, 30, 3, -8, 16, 8, 1)
    return data


def check_replay_provenance(series):
    archive = series["replay"]
    issued = archive["provenance"]
    run = series["result"]["spkSeries"]["provenance"]
    assert archive["schemaVersion"] == 2 and issued["appliedSpkStateLimit"] == 5
    assert run["buildId"] == issued["coreBuildId"] and run["routeValidationVersion"] == issued["routeValidationVersion"] == 2
    assert issued["buildId"] and issued["coreBuildId"] and run["appliedSpkStateLimit"] == 5
    with patch.dict(os.environ, {"SPICENET_MAX_SPK_STATES": "8"}):
        rerun = command("db-calculation-replay", data=archive)
    assert rerun["matchesRecordedOutput"] and rerun["replay"]["provenance"] == issued
    assert rerun["result"]["spkSeries"]["provenance"]["appliedSpkStateLimit"] == 8

    legacy = copy.deepcopy(archive)
    legacy["schemaVersion"] = 1
    del legacy["provenance"]
    assert command("db-calculation-replay", data=legacy)["matchesRecordedOutput"]
    hint = "accepted by the previous route rules"
    for engine, dispatch, workers in (("Meridian", "Chunked", 1), ("Geodesic", "Direct", 5)):
        for source in (legacy, archive):
            rejected = copy.deepcopy(source)
            route = rejected["request"]["spkBatch"]["engineOptions"]
            route.update(engine=engine, dispatch=dispatch, maxDegreeOfParallelism=workers)
            reply = command("db-calculation-replay", data=rejected, error="InvalidOptions")
            assert (hint in reply["detail"]) == (source is legacy)
    legacy["request"]["spkBatch"]["engineOptions"]["chunkSize"] = 0
    assert hint not in command("db-calculation-replay", data=legacy, error="InvalidOptions")["detail"]
    missing_issuer = copy.deepcopy(archive)
    del missing_issuer["provenance"]
    command("db-calculation-replay", data=missing_issuer, error="InvalidCalculationReplay")
    inconsistent = copy.deepcopy(archive)
    inconsistent["provenance"]["appliedSpkStateLimit"] = 1
    command("db-calculation-replay", data=inconsistent, error="InvalidCalculationReplay")


def main():
    utc = "2000-01-01T11:58:55.816Z"
    start, end = "1999-12-31T00:00:00Z", "2000-01-02T00:00:00Z"
    with patch.dict(os.environ, {"SPICENET_MAX_PARALLELISM": "4", "SPICENET_MAX_SPK_STATES": "5"}), tempfile.TemporaryDirectory(prefix="spice-meridian-cli-") as folder:
        root = Path(folder)
        store = root / "store"
        state = {"positionKm": dict(x=4, y=0, z=0), "velocityKmPerSecond": dict(x=0, y=1, z=0)}
        source = dict(schemaVersion=1, targetNaifId=301, centerNaifId=399, frame="J2000",
                      samples=[dict(epochUtc=utc, state=state)])
        originals = dict(lsk=(HERE / "Fixtures/naif0012.tls").read_bytes(), gm=b"4", spk=linear_spk(),
                         history=json.dumps(source).encode("utf-8"))
        members = []
        for role, data in originals.items():
            path = root / role
            path.write_bytes(data)
            members.append(pin_member(store, role, path, f"https://example.org/{role}",
                                      hashlib.sha256(data).hexdigest(), start, end))
        selection, _ = register(store, "astronomy", members, utc)
        spk = command("db-spk", store, LIMIT, data=dict(selection, targetNaifId=301, observerNaifId=399, frameNaifId=1))
        assert spk["result"]["state"]["velocityKmPerSecond"] == dict(x=.125, y=.25, z=.375)
        history = command("db-history", store, LIMIT, data=dict(selection, targetNaifId=301, centerNaifId=399, maxGapSeconds=1))
        assert history["result"]["history"]["meanRadiusKm"] == 4
        invalid_history = dict(selection, targetNaifId=301, centerNaifId=399, maxGapSeconds=-1)
        rejected = command("db-history", store, LIMIT, data=invalid_history, error="InvalidMaxGapSeconds")
        assert "detail" not in rejected
        invalid_replay = copy.deepcopy(history["replay"])
        invalid_replay["request"]["history"]["maxGapSeconds"] = -1
        rejected = command("db-calculation-replay", data=invalid_replay, error="InvalidMaxGapSeconds")
        assert "detail" not in rejected
        for reply in (spk, history):
            assert command("db-calculation-replay", data=reply["replay"])["matchesRecordedOutput"]
        sample = dict(targetNaifId=301, observerNaifId=399, frameNaifId=1, epochUtc=utc)
        route = dict(engine="Geodesic", dispatch="Chunked", maxDegreeOfParallelism=4, chunkSize=2)
        reverse = dict(sample, targetNaifId=399, observerNaifId=301)
        samples = [sample, reverse, dict(reverse, epochUtc="2000-01-01T11:58:56.816Z"),
                   dict(sample, epochUtc="2000-01-01T11:58:54.816Z"), sample]
        series = command("db-spk-batch", store, LIMIT, data=dict(selection, samples=samples, engineOptions=route))
        check_replay_provenance(series)
        states = series["result"]["spkSeries"]["states"]
        assert len(states) == len(samples)
        for row, actual in zip(samples, states):
            single = dict(selection, targetUtc=row["epochUtc"], targetNaifId=row["targetNaifId"],
                          observerNaifId=row["observerNaifId"], frameNaifId=1)
            expected = command("db-spk", store, LIMIT, data=single)["result"]["state"]
            for field in ("positionKm", "velocityKmPerSecond"):
                assert bits(actual[field]) == bits(expected[field]), (row, field)
        assert command("db-calculation-replay", data=series["replay"])["matchesRecordedOutput"]
        with patch.dict(os.environ, {"SPICENET_MAX_SPK_STATES": "4"}):
            normal = command("db-spk-batch", store, LIMIT, data=dict(selection, samples=samples, engineOptions=route),
                             error="SpkStateLimitExceeded")
            replay = command("db-calculation-replay", data=series["replay"], error="SpkStateLimitExceeded")
            assert normal["detail"] == replay["detail"] == "requested=5, limit=4"
        bad_route = copy.deepcopy(series["replay"])
        bad_route["request"]["spkBatch"]["engineOptions"]["maxDegreeOfParallelism"] = 5
        command("db-calculation-replay", data=bad_route, error="ParallelismLimitExceeded")
        altered = copy.deepcopy(history["replay"])
        altered["expected"]["historySha256"] = "0" * 64
        command("db-calculation-replay", data=altered, error="ReplayOutputMismatch")
        incomplete = copy.deepcopy(source)
        del incomplete["samples"][0]["state"]["positionKm"]["z"]
        broken_file = root / "missing-z.json"
        broken_file.write_text(json.dumps(incomplete), encoding="utf-8")
        broken_history = pin_member(store, "history", broken_file, "https://example.org/missing-z",
                                    hashlib.sha256(broken_file.read_bytes()).hexdigest(), start, end)
        bad_set, _ = register(store, "missing-coordinate", [m for m in members if m["role"] != "history"] + [broken_history], utc)
        command("db-history", store, LIMIT, data=dict(bad_set, targetNaifId=301, centerNaifId=399, maxGapSeconds=1),
                error="InvalidHistoryAsset")
        gm = next(m["pin"] for m in members if m["role"] == "gm")
        elements = dict(semiMajorAxisKm=4, eccentricity=0, inclinationRad=0, ascendingNodeRad=0,
                        argumentOfPeriapsisRad=0, meanAnomalyRad=0, epochTdbSeconds=0)
        samples = [dict(elements=elements, targetTdbSeconds=t, settings=dict(anomalyToleranceRad=1e-12, maxIterations=32))
                   for t in (0, .25, .5, 1, 2)]
        vectors = []
        orbit_args = (store, gm["id"], gm["version"], gm["source"], gm["sha256"], LIMIT)
        for engine, dispatch, dop in (("Meridian", "Direct", 1), ("Geodesic", "Direct", 1), ("Geodesic", "Chunked", 4)):
            opts = dict(engine=engine, dispatch=dispatch, maxDegreeOfParallelism=dop, chunkSize=2)
            request = dict(validFromTdbSeconds=0, validThroughTdbSeconds=2, maxDegreeOfParallelism=dop,
                           maxObjects=len(samples), objects=samples, engineOptions=opts)
            reply = command("orbit-batch", *orbit_args, data=request)
            assert reply["provenance"]["route"]["engine"] == engine and reply["provenance"]["fallbackCount"] == 0
            accepted = command("db-spk-batch", store, LIMIT, data=dict(selection, samples=[sample], engineOptions=opts))
            assert command("db-calculation-replay", data=accepted["replay"])["matchesRecordedOutput"]
            vectors.append([bits(item["state"]["positionKm"]) + bits(item["state"]["velocityKmPerSecond"])
                            for item in reply["results"]])
        assert vectors[0] == vectors[1] == vectors[2]
        for engine, dispatch, dop, width, error in (
            ("Meridian", "Chunked", 1, 2, "InvalidOptions"),
            ("Meridian", "Chunked", 5, 2, "InvalidOptions"),
            ("Meridian", "Direct", 2, 2, "InvalidOptions"),
            ("Geodesic", "Direct", 2, 2, "InvalidOptions"),
            ("Geodesic", "Chunked", 4, 0, "InvalidOptions"),
            ("Geodesic", "Chunked", 5, 2, "ParallelismLimitExceeded"),
        ):
            opts = dict(engine=engine, dispatch=dispatch, maxDegreeOfParallelism=dop, chunkSize=width)
            orbit_input = dict(request, maxDegreeOfParallelism=dop, engineOptions=opts)
            db_input = dict(selection, samples=[sample], engineOptions=opts)
            orbit = command("orbit-batch", *orbit_args, data=orbit_input, error=error)
            db = command("db-spk-batch", store, LIMIT, data=db_input, error=error)
            archived = copy.deepcopy(series["replay"])
            archived["request"]["spkBatch"]["engineOptions"] = opts
            replay = command("db-calculation-replay", data=archived, error=error)
            if error == "InvalidOptions":
                assert orbit["detail"] == db["detail"] == replay["detail"]
                assert f"engine={engine}, dispatch={dispatch}, maxDegreeOfParallelism={dop}" in db["detail"]
            if engine == "Meridian" and dispatch == "Chunked" and dop == 5:
                missing_gm = (store, "absent-gm", *orbit_args[2:])
                missing_set = dict(db_input, id="absent-set")
                assert command("orbit-batch", *missing_gm, data=orbit_input, error=error)["detail"] == db["detail"]
                assert command("db-spk-batch", store, LIMIT, data=missing_set, error=error)["detail"] == db["detail"]
    print("PASS  DB SPK, sampled history, self-contained replay and named orbital engine routes")


if __name__ == "__main__":
    main()
