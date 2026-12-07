"""Offline N0067 comparison. Supply a private JSON list of pinned local test assets."""
from copy import deepcopy
from fractions import Fraction
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import sys
import tempfile

import spiceypy as sp
from sgp4_cli_smoke import invoke


def compare(store, selection, roles, query, expected, *, text=False, max_ulps=4):
    order = dict(metaKernelRole=roles) if isinstance(roles, str) else dict(roles=roles)
    request = dict(selection, selection=order, query=query)
    answer = invoke("db-text-kernel", store, "1048576", data=request)
    field = "strings" if text else "numbers"
    actual = answer["value"][field]
    assert len(actual) == len(expected), query
    if text:
        assert actual == list(expected), (query, actual, expected)
    else:
        # N0067's decimal reader and the managed binary64 reader can round differently.
        errors = [abs(a - b) / math.ulp(float(b)) for a, b in zip(actual, expected)]
        assert all(e <= max_ulps for e in errors), (query, max(errors), actual, expected)
        print(query, "maximum difference in ULPs", max(errors), flush=True)
    record = answer["replay"]
    repeated = invoke("text-kernel-replay", data=record)
    assert repeated["verifiedOriginalOutput"] and repeated["value"] == answer["value"]
    return answer


def short_pck(store, selection, path):
    sp.kclear()
    sp.furnsh(path)
    distinguishing_et = 123456791.123
    for et in (0., 43200., -86400., distinguishing_et):
        angles = []
        for op, variable in (("PoleRa", "POLE_RA"), ("PoleDec", "POLE_DEC"), ("PrimeMeridian", "PM")):
            count, raw = sp.bodvcd(399, variable, 3)
            assert count == 2
            if et == 0:
                compare(store, selection, ["short"], dict(operation=op, body=399), raw[:count])
            # Evaluate the exact rational polynomial, rounding only its final result to binary64.
            t = Fraction.from_float(et) / (86400 if op == "PrimeMeridian" else 3155760000)
            expected = float(sum(Fraction.from_float(float(c)) * t**i for i, c in enumerate(raw[:count])))
            result = compare(store, selection, ["short"], dict(operation="Evaluate" + op, body=399, number=et),
                             [expected], max_ulps=1)
            angles.append(result["value"]["numbers"][0])
        ra, dec, pm = map(math.radians, angles)
        matrix = sp.eul2m(pm, math.pi / 2 - dec, ra + math.pi / 2, 3, 1, 3)
        reference = sp.tipbod("J2000", 399, et)
        error = abs(matrix - reference).max()
        assert error == 0, (et, error)
        print("two-coefficient PCK: ET, maximum matrix entry difference", et, error)
        if et == distinguishing_et:
            count, coeff = sp.bodvcd(399, "POLE_RA", 3)
            alternate = sp.polyds(coeff[:count], count - 1, 0, (et / 86400.) / 36525.)[0]
            assert abs(alternate - angles[0]) == math.ulp(angles[0])
            other = sp.eul2m(pm, math.pi / 2 - dec, math.radians(alternate) + math.pi / 2, 3, 1, 3)
            alternate_error = abs(other - reference).max()
            assert alternate_error > 0, "epoch must distinguish the two division orders"
            print("two-division control: raw RA 1 ULP, maximum matrix entry difference", alternate_error)


def near_epoch_clock(store, selection, path):
    sp.kclear()
    sp.furnsh(path)
    for ticks in (4.9, 5., 5.1):
        et = sp.sct2e(-42, ticks)
        label = sp.scdecd(-42, ticks)
        for op, arg, expected in (
                ("TicksToEt", dict(number=ticks), et), ("EtToTicks", dict(number=et), sp.sce2c(-42, et)),
                ("ClockToEt", dict(reading=label), sp.scs2e(-42, label)), ("EtToClock", dict(number=et), sp.sce2s(-42, et))):
            compare(store, selection, "near-mk", dict(operation=op, spacecraft=-42, **arg),
                    [expected], text=isinstance(expected, str))


def replay_budgets(store, selection, assets):
    sizes = {a["role"]: Path(a["path"]).stat().st_size for a in assets}
    physical = sum(sizes.values())
    ordered = 6 * sizes["pck"]
    assert physical < ordered
    request = dict(selection, selection=dict(metaKernelRole="budget"), query=dict(operation="Radii", body=399),
                   orderedBytes=ordered)
    prior = os.environ.get("SPICENET_MAX_REPLAY_ASSET_BYTES")
    try:
        os.environ["SPICENET_MAX_REPLAY_ASSET_BYTES"] = str(physical)
        normal = invoke("db-text-kernel", store, str(max(sizes.values())), data=request)
        small_request = dict(request, selection=dict(roles=["extra"]))
        small = invoke("db-text-kernel", store, str(sizes["extra"]), data=small_request)
        assert small["value"]["numbers"] == [1, 2, 3]
        assert invoke("text-kernel-replay", data=small["replay"])["verifiedOriginalOutput"]
        invoke("db-text-kernel", store, str(sizes["extra"] - 1), data=small_request, expected="ResourceLimit")
        for limit in (sizes["budget"] - 1, sizes["budget"]):
            invoke("db-text-kernel", store, str(limit), data=request, expected="ResourceLimit")
        record = normal["replay"]
        assert record["limits"] == dict(perAssetBytes=max(sizes.values()), orderedBytes=ordered)
        repeated = invoke("text-kernel-replay", data=record)
        assert repeated["verifiedOriginalOutput"] and repeated["value"] == normal["value"]
        invoke("db-text-kernel", store, str(max(sizes.values())), data=dict(request, orderedBytes=ordered - 1),
               expected="ResourceLimit")
        os.environ["SPICENET_MAX_REPLAY_ASSET_BYTES"] = str(physical - 1)
        invoke("text-kernel-replay", data=record, expected="ReplayAssetLimitExceeded")
    finally:
        if prior is None:
            os.environ.pop("SPICENET_MAX_REPLAY_ASSET_BYTES", None)
        else:
            os.environ["SPICENET_MAX_REPLAY_ASSET_BYTES"] = prior
    print("Replay byte boundaries: physical, ordered", physical, ordered, flush=True)


def run(settings, stage):
    assert sp.tkvrsn("TOOLKIT") == "CSPICE_N0067"
    assets = list(settings["assets"])
    with tempfile.TemporaryDirectory() as store:
        # The synthetic fixtures and CSPICE's relative MK paths stay inside the test directory.
        origin = Path.cwd()
        source_tree = Path(store) / "inputs"
        source_tree.mkdir()
        def fixture(role, name, contents):
            path = source_tree / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(contents.encode("ascii"))
            pin = dict(id=name, version="1", source=settings["fixtureSource"] + "/" + name,
                       sha256=hashlib.sha256(path.read_bytes()).hexdigest())
            assets.append(dict(role=role, path=str(path), pin=pin))
        if stage not in ("pool", "pck"):
            for a in assets:
                dest = source_tree / a["pin"]["id"]
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(a["path"], dest)
            fixture("extra", "kernels/extra", "KPL/FK\n\\begindata\nBODY399_RADII = (1 2 3)\nx += ('one')\n")
            fixture("short", "short-pck", "KPL/PCK\n\\begindata\nBODY399_POLE_RA=(0 1024)\n"
                    "BODY399_POLE_DEC=(47 -3)\nBODY399_PM=(25 0.00390625)\n")
            fixture("near", "near-clock", "KPL/SCLK\n\\begindata\nSCLK_DATA_TYPE_42=1\nSCLK01_TIME_SYSTEM_42=2\n"
                    "SCLK01_N_FIELDS_42=2\nSCLK01_MODULI_42=(1000 10)\nSCLK01_OFFSETS_42=(0 1)\n"
                    "SCLK01_OUTPUT_DELIM_42=2\nSCLK_PARTITION_START_42=(10 20)\nSCLK_PARTITION_END_42=(29 49)\n"
                    "SCLK01_COEFFICIENTS_42=(0 -1 2)\n")
            fixture("near-mk", "near-mk", "KPL/MK\n\\begindata\nKERNELS_TO_LOAD=('kernels/lsk' 'near-clock')\n")
            fixture("budget", "budget", "KPL/MK\n\\begindata\nKERNELS_TO_LOAD=(" + " 'kernels/pck'" * 6 + ")\n")
            for role, names in (("mk", ["$K/pck", "$K/lsk", "$K/sclk", "$K/extra", "$K/extra"]),
                                ("reverse", ["$K/extra", "$K/pck"]), ("missing", ["absent"]),
                                ("nested", ["mk"])):
                items = ", ".join("'" + s + "'" for s in names)
                fixture(role, role, "KPL/MK\n\\begindata\nPATH_SYMBOLS = ('K')\nPATH_VALUES = ('ker+' 'nels')\n"
                        + "KERNELS_TO_LOAD = (" + items.replace("'$K/pck'", "'$K/p+' 'ck'") + ")\n")
        members = []
        for asset in assets:
            pin = asset["pin"]
            invoke("asset-register", store, pin["id"], pin["version"], pin["source"], pin["sha256"],
                   "1048576", asset["path"], "2020-01-01T00:00:00Z")
            members.append(dict(role=asset["role"], pin=pin, validFromUtc="1990-01-01T00:00:00Z",
                                validThroughUtc="2030-01-01T00:00:00Z"))
        reg = invoke("db-register", store, "1048576", data=dict(id="text", version="1", members=members))
        selection = dict(id="text", version="1", setSha256=reg["registration"]["setSha256"],
                         targetUtc="2000-01-01T12:00:00Z")
        paths = {a["role"]: a["path"] for a in assets}
        for role, names in {"pck": ["BODY399_RADII", "BODY301_PM", "BODY3_NUT_PREC_ANGLES"],
                            "gm": ["BODY399_GM"], "sclk": ["SCLK_KERNEL_ID", "SCLK01_COEFFICIENTS_82"],
                            "lsk": ["DELTET/DELTA_AT"]}.items():
            sp.kclear()
            sp.furnsh(paths[role])
            for name in names:
                record = compare(store, selection, [role], dict(operation="Variable", name=name),
                                 sp.gdpool(name, 0, 10000))["replay"]
        bad = deepcopy(record)
        bad["query"]["name"] = "DELTET/M"
        invoke("text-kernel-replay", data=bad, expected="ReplayMismatch")
        request = dict(selection, selection=dict(roles=["pck"]), query=dict(operation="Variable", name="MISSING"))
        invoke("db-text-kernel", store, "1048576", data=request, expected="MissingVariable")
        print("Four pinned assets, seven N0067 kernel variables, record-only replay and tampering checked")
        sp.kclear()
        if stage == "pool":
            return
        sp.furnsh(paths["pck"])
        sp.furnsh(paths["gm"])
        for body in (399, 301):
            for op, item in (("Radii", "RADII"), ("GM", "GM"), ("PoleRa", "POLE_RA"),
                             ("PoleDec", "POLE_DEC"), ("PrimeMeridian", "PM")):
                count, reference = sp.bodvcd(body, item, 3)
                compare(store, selection, ["gm" if op == "GM" else "pck"], dict(operation=op, body=body), reference[:count])
        print("Earth and Moon radii, GM and three orientation polynomials compared against N0067")
        sp.kclear()
        if stage == "pck":
            return
        try:
            os.chdir(source_tree)
            sp.furnsh(paths["mk"])
            record = compare(store, selection, "mk", dict(operation="Radii", body=399), sp.gdpool("BODY399_RADII", 0, 3))["replay"]
            assert [m["role"] for m in record["resolvedMembers"]] == ["pck", "lsk", "sclk", "extra", "extra"]
            compare(store, selection, "mk", dict(operation="Variable", name="x"), sp.gcpool("x", 0, 10), text=True)
            forged = deepcopy(record)
            forged["resolvedMembers"].reverse()
            invoke("text-kernel-replay", data=forged, expected="ReplayMismatch")
            forged = deepcopy(record)
            forged["resolvedMembers"][0]["pin"]["version"] += "-changed"
            invoke("text-kernel-replay", data=forged, expected="ReplayMismatch")
            for bad in ("missing", "nested"):
                req = dict(selection, selection=dict(metaKernelRole=bad), query=dict(operation="Variable", name="x"))
                invoke("db-text-kernel", store, "1048576", data=req, expected="InvalidSelection")
            extra = next(asset for asset in assets if asset["role"] == "extra")
            second_pin = dict(extra["pin"], version="2")
            invoke("asset-register", store, second_pin["id"], second_pin["version"], second_pin["source"],
                   second_pin["sha256"], "1048576", extra["path"], "2020-01-01T00:00:00Z")
            second_member = dict(next(m for m in members if m["role"] == "extra"), role="extra-v2", pin=second_pin)
            ambiguous = invoke("db-register", store, "1048576",
                               data=dict(id="text", version="2", members=[*members, second_member]))
            req = dict(selection, version="2", setSha256=ambiguous["registration"]["setSha256"],
                       selection=dict(metaKernelRole="mk"), query=dict(operation="Variable", name="x"))
            invoke("db-text-kernel", store, "1048576", data=req, expected="InvalidSelection")
            sp.kclear()
            sp.furnsh(paths["reverse"])
            compare(store, selection, "reverse", dict(operation="Radii", body=399), sp.gdpool("BODY399_RADII", 0, 3))
            print("MK pin resolution, both orders, repeated increments, rejected members and altered replay checked")
            if stage == "mk":
                return
            replay_budgets(store, selection, assets)
            for bad_query in (dict(operation="Radii", spacecraft=-42), dict(operation="TicksToEt", body=399), dict(name="X")):
                req = dict(selection, id="absent", selection=dict(roles=["absent"]), query=bad_query)
                invoke("db-text-kernel", store, "1048576", data=req, expected="InvalidQuery")
            short_pck(store, selection, paths["short"])
            near_epoch_clock(store, selection, paths["near-mk"])
            sp.kclear()
            sp.furnsh(paths["mk"])
            triples = sp.gdpool("SCLK01_COEFFICIENTS_82", 0, 10000)
            knots = (triples[3], triples[-3])
            for ticks in (0, 1.25, 1000000.5, knots[0]-1, knots[0], knots[0]+1, knots[1]):
                et = sp.sct2e(-82, ticks)
                label = sp.scdecd(-82, ticks)
                for op, arg, expected in (
                    ("TicksToEt", dict(number=ticks), et), ("EtToTicks", dict(number=et), sp.sce2c(-82, et)),
                    ("DecodeClock", dict(number=ticks), label), ("EncodeClock", dict(reading=label), sp.scencd(-82, label)),
                    ("ClockToEt", dict(reading=label), sp.scs2e(-82, label)), ("EtToClock", dict(number=et), sp.sce2s(-82, et))):
                    compare(store, selection, "mk", dict(operation=op, spacecraft=-82, **arg),
                            [expected], text=isinstance(expected, str))
            print("Cassini clock in both directions, including fractional ticks and correlation knots, checked")
        finally:
            sp.kclear()
            os.chdir(origin)


if __name__ == "__main__":
    run(json.loads(Path(sys.argv[1]).read_text(encoding="utf-8")), sys.argv[2])
