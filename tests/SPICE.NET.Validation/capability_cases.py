"""Prepare mounted-host cases using the registered assets from the group two and three oracles."""
import argparse
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory

import spiceypy as sp
from group_three_db_oracle import register, select


def prepare(group_two, group_three, store):
    if sp.tkvrsn("TOOLKIT") != "CSPICE_N0067":
        raise RuntimeError("expected CSPICE N0067")
    manifest = json.loads(group_two.read_bytes())
    assets = {x["role"]: x for x in manifest["assets"]}
    states = [x for x in json.loads(group_three.read_bytes()) if x.get("label") in ("8", "13", "21")]
    if sorted(x["label"] for x in states) != ["13", "21", "8"]:
        raise ValueError("expected one registered asset for each SPK type 8, 13 and 21")
    members = {role: register(store, assets[role]) for role in ("lsk", "pck", "sclk")}
    utc = "2000-01-01T12:00:00Z"
    lsk = select(store, "cap-time", [members["lsk"]], utc)
    pck = select(store, "cap-pck", [members["pck"]], utc)
    with TemporaryDirectory() as directory:
        mk = Path(directory) / "clock.tm"
        mk.write_bytes(b"KPL/MK\n\\begindata\nKERNELS_TO_LOAD=('kernels/lsk' 'kernels/sclk')\n")
        pin = dict(id="cap-clock-mk", version="1", source=manifest["fixtureSource"] + "/clock.tm",
                   sha256=hashlib.sha256(mk.read_bytes()).hexdigest())
        meta = register(store, dict(role="mk", path=mk, pin=pin))
    clock = select(store, "cap-clock-mk", [meta, members["lsk"], members["sclk"]], utc)
    cases = []

    def add(name, kind, data, cli, replay, reference=()):
        cases.append(dict(name=name, operation="spice." + kind, request=data, cli=cli, replay=replay, reference=reference))

    def ref(path, value, atol=1e-12, rtol=1e-12):
        return dict(path=path, value=float(value), atol=atol, rtol=rtol)

    sp.kclear()
    try:
        for role in ("lsk", "pck", "sclk"):
            sp.furnsh(assets[role]["path"])
        point = dict(point=dict(system="Rectangular", x=3, y=4, z=-0.0), target="Latitudinal")
        polar = sp.reclat([3, 4, -0.0])
        add("point", "coordinates", point, "coordinate-convert", "coordinate-replay",
            [ref([key], v) for key, v in zip(("radius", "longitudeRad", "latitudeRad"), polar, strict=True)])
        win = dict(operation="Intersection", left=[dict(start=1, end=5)], right=[dict(start=3, end=7)])
        left, right = sp.utils.support_types.SPICEDOUBLE_CELL(2), sp.utils.support_types.SPICEDOUBLE_CELL(2)
        sp.wninsd(1, 5, left)
        sp.wninsd(3, 7, right)
        interval = sp.wnfetd(sp.wnintd(left, right), 0)
        add("window", "window", win, "window-evaluate", "window-replay",
            [ref(["intervals", 0, k], v, 0, 0) for k, v in zip(("start", "end"), interval, strict=True)])
        add("time", "time", dict(lsk, query=dict(target="Tdb", maxIterations=8)), "db-time", "db-calculation-replay",
            [ref(["time", "nanoseconds"], sp.str2et(utc[:-1]) * 1e9, 2, 0)])
        # NAIF Frames Required Reading, mean equator and equinox of date, IAU 1976.
        frame_id = 1890001
        sp.pipool("FRAME_CAP_MOD", [frame_id])
        for name, v in dict(CLASS=5, CLASS_ID=frame_id, CENTER=399).items():
            sp.pipool(f"FRAME_{frame_id}_{name}", [v])
        for name, v in dict(NAME="CAP_MOD", RELATIVE="J2000", DEF_STYLE="PARAMETERIZED",
                            FAMILY="MEAN_EQUATOR_AND_EQUINOX_OF_DATE", PREC_MODEL="EARTH_IAU_1976",
                            ROTATION_STATE="ROTATING").items():
            sp.pcpool(f"FRAME_{frame_id}_{name}", [v])
        frame_epoch = "2020-01-01T00:00:00Z"
        mod = sp.pxform("J2000", "CAP_MOD", sp.str2et(frame_epoch[:-1])) @ [1, 2, 3]
        frame_request = dict(lsk, targetUtc=frame_epoch,
                             query={"from": "J2000", "to": "Mod", "positionKm": dict(x=1, y=2, z=3)})
        add("frame", "frame", frame_request, "db-frame", "db-calculation-replay",
            [ref(["positionKm", axis], v) for axis, v in zip("xyz", mod, strict=True)])
        radii = sp.bodvrd("MOON", "RADII", 3)[1]
        def text_input(db, roles, op, **fields):
            return dict(db, selection=dict(roles=roles), query=dict(operation=op, **fields))
        add("radii", "pck", text_input(pck, ["pck"], "Radii", body=301), "db-text-kernel", "text-kernel-replay",
            [ref(["numbers", i], v) for i, v in enumerate(radii)])
        et = 123456791.123
        add("lunar-rotation", "pck", text_input(pck, ["pck"], "J2000ToIau", body=301, number=et),
            "db-text-kernel", "text-kernel-replay",
            [ref(["numbers", i], v, 1e-12, 0) for i, v in enumerate(sp.tipbod("J2000", 301, et).ravel())])
        clock_request = dict(clock, selection=dict(metaKernelRole="mk"),
                             query=dict(operation="TicksToEt", spacecraft=-82, number=1.25))
        add("cassini-clock", "sclk", clock_request,
            "db-text-kernel", "text-kernel-replay", [ref(["numbers", 0], sp.sct2e(-82, 1.25), 1e-6, 0)])
        for asset in states:
            target, observer, frame, epoch = asset["query"]
            db = select(store, "cap-spk-" + asset["label"], [members["lsk"], register(store, asset)], epoch)
            sp.furnsh(asset["path"])
            for mode in (("NONE", "LT", "LT+S", "CN", "CN+S") if asset["label"] == "21" else ("NONE",)):
                q = dict(targetNaifId=target, observerNaifId=observer, frameNaifId=frame, correction=mode)
                state, _ = sp.spkez(target, sp.str2et(epoch[:-1]), sp.frmnam(frame), mode, observer)
                refs = [ref(["state", vector, axis], state[3 * j + i], 1e-6 if j == 0 else 1e-10, 1e-12)
                        for j, vector in enumerate(("positionKm", "velocityKmPerSecond")) for i, axis in enumerate("xyz")]
                add("spk-" + asset["label"] + "-" + mode, "spk", dict(db, query=q), "db-spk", "db-calculation-replay", refs)
            sp.unload(asset["path"])
        cases.append(dict(name="unregistered", operation="spice.time",
                          request=dict(lsk, id="absent", query=dict(target="Tdb", maxIterations=8)), error="Missing"))
        cases.append(dict(name="missing-coefficient", operation="spice.pck",
                          request=text_input(pck, ["pck"], "Radii", body=-123456), error="MissingVariable"))
        cases.append(dict(name="null-query", operation="spice.time", request=dict(lsk, query=None), error="InvalidArguments"))
        cases.append(dict(name="wrong-query-family", operation="spice.pck", request=clock_request, error="InvalidQuery"))
    finally:
        sp.kclear()
    return cases


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("group_two", "group_three", "store", "cases"):
        parser.add_argument(arg, type=Path)
    args = parser.parse_args()
    args.cases.write_text(json.dumps(prepare(args.group_two, args.group_three, args.store)), encoding="utf-8")
