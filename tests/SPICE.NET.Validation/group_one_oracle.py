"""Compare the Release CLI with N0067 on the same inputs and kernel (SpiceyPy)."""
from copy import deepcopy
from datetime import date, timedelta
import itertools
import math
import subprocess
import tempfile
from pathlib import Path
from unittest.mock import patch

import spiceypy as sp
from sgp4_cli_smoke import HERE, invoke, parse_cli_response


def check_missing(record, path, args=(), error="InvalidJson"):
    altered = deepcopy(record)
    parent = altered
    *ancestors, field = path.split(".")
    for name in ancestors:
        parent = parent[name]
    del parent[field]
    invoke("utility-replay", *args, data=altered, expected=error)


def required_paths(obj, prefix="request"):
    for name, value in obj.items():
        path = prefix + "." + name
        if name not in ("knownParabola", "picosecondRemainder", "format", "precision", "picture"):
            yield path
        if isinstance(value, dict):
            yield from required_paths(value, path)


def replay_omissions():
    axes = dict(a="X", b="Y", c="Z")
    angles = dict(left=.3, middle=.5, right=-.2)
    matrix = invoke("euler-to-matrix", data=dict(axes, angles=angles))["value"]
    elements = dict(periapsisKm=7000., eccentricity=.4, inclinationRad=.7, ascendingNodeRad=.8,
                    argumentOfPeriapsisRad=.9, meanAnomalyRad=.4, epochTdbSeconds=123., gm=398600.4418)
    state = invoke("conic-to-state", data=elements)["value"]
    ellipse = invoke("conic-to-elliptic", data=elements)["value"]
    cases = {"euler-to-matrix": dict(axes, angles=angles), "matrix-to-euler": dict(axes, matrix=matrix),
             "rotation-axis": dict(matrix=matrix), "two-vector-frame": dict(a="X", b="Y", primary=matrix["rowX"], inPlane=matrix["rowY"]),
             "conic-to-state": elements, "state-to-conic": dict(state=state, epochTdbSeconds=123., gm=elements["gm"]),
             "elliptic-to-conic": dict(elements=ellipse, gm=elements["gm"]), "conic-to-elliptic": elements}
    count = 0
    for cmd, data in cases.items():
        record = invoke(cmd, data=data)["replay"]
        for path in required_paths(record["request"]):
            check_missing(record, path)
            count += 1
    print(f"{count} missing request fields rejected across eight geometry commands")


def value_and_replay(command, data):
    reply = invoke(command, data=data)
    replay = invoke("utility-replay", data=reply["replay"])
    assert replay["verifiedOriginalOutput"] and replay["value"] == reply["value"]
    return reply["value"], replay["value"]


def value(command, data):
    return value_and_replay(command, data)[0]


def components(vector):
    return [vector[name] for name in ("x", "y", "z")]


def rows(matrix):
    return [components(matrix[name]) for name in ("rowX", "rowY", "rowZ")]


def singular_angles(axes, pole, matrix):
    direct, replay = value_and_replay("matrix-to-euler", dict(axes, matrix=matrix))
    for command, result in (("matrix-to-euler", direct), ("utility-replay", replay)):
        left = result["left"]
        assert type(left) in (int, float) and left == 0 and math.copysign(1, left) == 1, (
            command, "".join(axes.values()), pole, left)
    return direct


def check_signed_zero_json():
    negative, positive, integer = parse_cli_response("[-0, 0, 17]")
    assert negative == 0 and math.copysign(1, negative) == -1
    assert type(positive) is int and positive == 0 and type(integer) is int and integer == 17

    axes = dict(a="X", b="Y", c="X")
    identity = {row: dict(zip("xyz", values)) for row, values in zip(
        ("rowX", "rowY", "rowZ"), ((1, 0, 0), (0, 1, 0), (0, 0, 1)))}
    # Fix the wire tokens independently of the CLI serializer. Exercise the same
    # read, replay and sign checks used below for actual singular matrices.
    replies = {
        "matrix-to-euler": '{"ok":true,"replay":{},"value":{"left":0,"middle":0,"right":0}}',
        "utility-replay": '{"ok":true,"verifiedOriginalOutput":true,"value":{"left":0,"middle":0,"right":0}}',
    }
    for bad_command in (None, "matrix-to-euler", "utility-replay"):
        def response(args, **kwargs):
            command = args[-1]
            wire = replies[command]
            if command == bad_command:
                wire = wire.replace('"left":0', '"left":-0')
            return subprocess.CompletedProcess(args, 0, stdout=wire, stderr="")

        with patch("subprocess.run", side_effect=response):
            try:
                singular_angles(axes, 0, identity)
            except AssertionError as error:
                if bad_command is None:
                    raise
                (command, order, pole, left), = error.args
                assert (command, order, pole) == (bad_command, "XYX", 0)
                assert left == 0 and math.copysign(1, left) == -1
            else:
                assert bad_command is None, f"Missed negative zero from {bad_command}"
    print("JSON integer -0 preserved; direct and replay sign mutations both detected")


def check_n0067_pole(axes, order, pole):
    original = sp.eul2m(.37, pole, -.43, *order)
    matrix = {key: dict(zip("xyz", row)) for key, row in zip(("rowX", "rowY", "rowZ"), original)}
    angles = value("matrix-to-euler", dict(axes, matrix=matrix))
    rebuilt = sp.eul2m(angles["left"], angles["middle"], angles["right"], *order)
    distances = [math.dist(x, y) for x, y in zip(original, rebuilt)]
    assert all(d <= 1e-12 for d in distances), (axes, pole, distances)
    return max(distances)


def check_nearly_parallel_frames():
    primary = dict(x=1, y=1, z=6)
    other = dict(x=math.nextafter(1.0, 0.0), y=1, z=6)
    # With d = 1 - other.x, primary x other = d * (0, -6, 1) exactly.
    normal = (0, -6 / math.sqrt(37), 1 / math.sqrt(37))
    for a, b in itertools.permutations("XYZ", 2):
        basis = rows(value("two-vector-frame", dict(a=a, b=b, primary=primary, inPlane=other)))
        oriented = sp.vcrss(basis["XYZ".index(a)], basis["XYZ".index(b)])
        assert math.dist(oriented, normal) <= 1e-12, (a, b, "plane", oriented)
        for i, row in enumerate(basis):
            gram_row = [sp.vdot(row, other_row) for other_row in basis]
            assert math.dist(gram_row, [int(i == j) for j in range(3)]) <= 1e-12, (a, b, "Gram", i, gram_row)
        assert math.dist(sp.vcrss(basis[0], basis[1]), basis[2]) <= 1e-12, (a, b, "handedness")
    print("6 nearly parallel axis assignments reconstructed the plane and a right-handed orthonormal frame")


def rotations():
    count = 0
    worst = 0.0
    worst_external_row = 0.0
    signed = invoke("euler-to-matrix", data=dict(a="X", b="Y", c="X", angles=dict(left=-0.0, middle=0, right=0)))
    recorded_left = signed["replay"]["request"]["angles"]["left"]
    assert recorded_left == 0 and math.copysign(1, recorded_left) == -1, "CLI reader lost the negative-zero input"
    invoke("euler-to-matrix", data=dict(a="X", b="Y", c="X", angles={}), expected="InvalidJson")
    invoke("two-vector-frame", data=dict(a="X", b="Y", primary={"x": 1}, inPlane={"y": 1}), expected="InvalidJson")
    for a, b, c in itertools.product(range(3), repeat=3):
        if a == b or b == c:
            continue
        angles = [.37, .82, -.43]
        axes = dict(zip(("a", "b", "c"), ("XYZ"[a], "XYZ"[b], "XYZ"[c])))
        matrix = value("euler-to-matrix", dict(axes, angles=dict(zip(("left", "middle", "right"), angles))))
        expected = sp.eul2m(*angles, a+1, b+1, c+1)
        worst = max(worst, *(abs(x-y) for row, ref in zip(rows(matrix), expected) for x, y in zip(row, ref)))
        actual = value("matrix-to-euler", dict(axes, matrix=matrix))
        reference = sp.m2eul(expected, a+1, b+1, c+1)
        assert math.dist([actual[k] for k in ("left", "middle", "right")], reference) < 2e-14
        for pole in ((0, math.pi) if a == c else (-math.pi / 2, math.pi / 2)):
            locked = value("euler-to-matrix", dict(axes, angles=dict(left=.37, middle=pole, right=-.43)))
            angles_at_pole = singular_angles(axes, pole, locked)
            measured = [angles_at_pole[k] for k in ("left", "middle", "right")]
            at_pole = sp.m2eul(rows(locked), a+1, b+1, c+1)
            assert math.dist(measured, at_pole) < 2e-14, (axes, pole, measured, at_pole)
            rebuilt = sp.eul2m(*measured, a+1, b+1, c+1)
            assert max(math.dist(x, y) for x, y in zip(rows(locked), rebuilt)) <= 1e-12
            worst_external_row = max(worst_external_row, check_n0067_pole(axes, (a+1, b+1, c+1), pole))
        axis = value("rotation-axis", dict(matrix=matrix))
        unit, angle = sp.raxisa(expected)
        assert abs(axis["angleRad"]-angle) < 2e-14 and math.dist(components(axis["axis"]), unit) < 2e-14
        count += 1
    p, q = [2., 1., -1.], [3., -2., 5.]
    for a, b in itertools.permutations(range(3), 2):
        matrix = value("two-vector-frame", dict(primary=dict(zip("xyz", p)), a="XYZ"[a],
                                                inPlane=dict(zip("xyz", q)), b="XYZ"[b]))
        expected = sp.twovec(p, a+1, q, b+1)
        worst = max(worst, *(abs(x-y) for row, ref in zip(rows(matrix), expected) for x, y in zip(row, ref)))
    assert worst < 2e-14
    print(f"{count} Euler orders, {2*count} pole representatives, 6 two-vector frames, maximum matrix component difference {worst:.6g}")
    print(f"{2*count} N0067 pole matrices, maximum reconstructed row distance {worst_external_row:.17g}")


def conics():
    names = ["periapsisKm", "eccentricity", "inclinationRad", "ascendingNodeRad",
             "argumentOfPeriapsisRad", "meanAnomalyRad", "epochTdbSeconds", "gm"]
    worst_r = worst_v = 0
    count = 0
    ellipse = dict(semiMajorAxisKm=10000., eccentricity=.3, inclinationRad=.7, ascendingNodeRad=.8,
                   argumentOfPeriapsisRad=.9, meanAnomalyRad=.4, epochTdbSeconds=123.)
    eight = value("elliptic-to-conic", dict(elements=ellipse, gm=398600.4418))
    assert eight["periapsisKm"] == 7000 and value("conic-to-elliptic", eight) == ellipse
    for e, m in itertools.product((.2, .75, 1., 1.25, 2.5), (-1.7, 0., .4)):
        values = [7000., e, .7, .8, .9, m, 123., 398600.4418]
        state = value("conic-to-state", dict(zip(names, values)))
        ref = sp.conics(values, values[6])
        worst_r = max(worst_r, math.dist(components(state["positionKm"]), ref[:3]))
        worst_v = max(worst_v, math.dist(components(state["velocityKmPerSecond"]), ref[3:]))
        request = dict(state=state, epochTdbSeconds=values[6], gm=values[7])
        if e == 1:
            invoke("state-to-conic", data=request, expected="AmbiguousConic")
        el = value("state-to-conic", dict(request, knownParabola=e==1))
        # N0067 can classify a numerically reconstructed parabola on either side of e=1.
        # For the declared parabola the reference is the original M, not an anomaly of that other branch.
        recovered = sp.oscelt(ref, values[6], values[7]) if e != 1 else values
        assert abs(el["periapsisKm"]-recovered[0]) < 1e-8
        for i in range(1, 6):
            difference = el[names[i]]-recovered[i]
            if 2 <= i <= 4 or i == 5 and e < 1:
                difference = math.remainder(difference, 2*math.pi)
            assert abs(difference) < 1e-11
        count += 1
    assert worst_r < 2e-8 and worst_v < 1e-11
    print(f"{count} conics, maximum position {worst_r:.6g} km, velocity {worst_v:.6g} km/s")


def times():
    lsk = HERE/"Fixtures/naif0012.tls"
    sp.furnsh(str(lsk))
    count = 0
    with tempfile.TemporaryDirectory() as temp:
        pin = [temp, "NAIF-LSK", "naif0012", "https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls",
               "678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B", "65536"]
        invoke("asset-register", *pin, str(lsk), "2026-12-03T00:00:00Z")
        args = [*pin, "1972-01-01", "2025-12-31"]
        time = dict(scale="Tdb", nanoseconds="0", utc=None)
        for mode in (dict(format="JulianDate", precision=6), dict(picture="YYYY")):
            record = invoke("time-format", *args, data=dict(et=time, **mode))["replay"]
            for path in [*required_paths(record["request"]), *required_paths(record["kernel"], "kernel")]:
                check_missing(record, path, args)
            for field in mode:
                check_missing(record, "request." + field, args, error="ReplayMismatch")
        for label in ("1983-04-13T12:09:14.274123", "2016-12-31T23:59:60.234567", "2017-01-01T00:00:00.123456"):
            et = sp.str2et(label)
            seconds = math.floor(et)
            picoseconds = round((et-seconds)*10**12)
            whole_ns, sub = divmod(seconds*10**12+picoseconds, 1000)
            time = dict(scale="Tdb", nanoseconds=str(whole_ns), utc=None, picosecondRemainder=sub)
            for fmt, name in zip(("C", "D", "ISOC", "ISOD", "J"), ("Calendar", "DayOfYear", "IsoCalendar", "IsoDayOfYear", "JulianDate")):
                actual = invoke("time-format", *args, data=dict(et=time, format=name, precision=3))["value"]
                assert actual == sp.et2utc(et, fmt, 3), (actual, fmt, label)
                count += 1
            for picture in ("YYYY-DOY HR:MN:SC.###", "DD Mon YYYY HR:MN:SC.### ::RND"):
                reply = invoke("time-format", *args, data=dict(et=time, picture=picture))
                actual = reply["value"]
                assert actual == sp.timout(et, picture), (actual, picture, label)
                assert invoke("utility-replay", *args, data=reply["replay"])["value"] == actual
                invoke("utility-replay", data=reply["replay"], expected="ReplayKernelMismatch")
                count += 1
        boundaries = 0
        for leap_day in ("1972-06-30", "1985-06-30", "1998-12-31", "2015-06-30", "2016-12-31"):
            following = str(date.fromisoformat(leap_day) + timedelta(days=1))
            for label in [leap_day + "T23:59:" + s for s in ("59.75", "60", "60.25", "60.999")] + [
                    following + "T00:00:00", following + "T00:00:00.25"]:
                et = sp.str2et(label)
                seconds = math.floor(et)
                ns, ps = divmod(seconds * 10**12 + round((et-seconds) * 10**12), 1000)
                time = dict(scale="Tdb", nanoseconds=str(ns), utc=None, picosecondRemainder=ps)
                result = invoke("time-format", *args, data=dict(et=time, format="JulianDate", precision=6))["value"]
                assert result == sp.et2utc(et, "J", 6), (label, result)
                boundaries += 1
        print(f"{boundaries} Julian date boundaries identical to N0067 at six decimal places")
    sp.kclear()
    print(f"{count} UTC strings identical to N0067")


if __name__ == "__main__":
    assert sp.tkvrsn("TOOLKIT") == "CSPICE_N0067"
    check_signed_zero_json()
    rotations()
    check_nearly_parallel_frames()
    conics()
    times()
    replay_omissions()
