"""Offline N0067 reference for registered SPKs. Supply a JSON array of pinned local assets."""
import hashlib
import json
import math
from pathlib import Path
import subprocess
import sys
import tempfile

import spiceypy as sp

VALIDATION = Path(__file__).resolve().parent / "bin/Release/net10.0/SPICE.NET.Validation.dll"


def compare(asset):
    path = Path(asset["path"]).resolve()
    digest = hashlib.sha256(path.read_bytes()).hexdigest().upper()
    assert digest == asset["sha256"].upper()
    cases = []
    sp.kclear()
    sp.furnsh(str(path))
    try:
        if asset.get("reception"):
            for target, observer in asset.get("pairs", ((301, 399), (399, 301), (4, 399))):
                for et in asset.get("epochs", (0., 123456791.123, 35996400., -86400.5)):
                    for mode in ("NONE", "LT", "LT+S", "CN", "CN+S"):
                        state, _ = sp.spkez(target, et, "J2000", mode, observer)
                        cases.append(dict(epochLabel=str(et), target=target, observer=observer, et=et,
                                          correction=mode, state=state.tolist()))
        else:
            handle = sp.dafopr(str(path))
            try:
                sp.dafbfs(handle)
                descriptors = []
                while sp.daffna():
                    descriptors.append(sp.dafgs())
                for descriptor in descriptors:
                    bounds, meta = sp.dafus(descriptor, 2, 6)
                    target, center, frame, kind, first, last = map(int, meta)
                    if kind != asset["type"]:
                        continue
                    epochs = {float(bounds[0]), float(bounds[1])}
                    epochs.update(asset.get("extraEpochs", []))
                    for i in range(1, 64):
                        epochs.add(float(bounds[0] + (bounds[1] - bounds[0]) * (i / 64)))
                    if kind == 13:
                        count = int(sp.dafgda(handle, last, last)[0])
                        times = sp.dafgda(handle, first + 6 * count, first + 7 * count - 1)
                        for idx in (0, 1, 99, 100, count - 1):
                            if idx < count and bounds[0] <= times[idx] <= bounds[1]:
                                epochs.add(float(times[idx]))
                    if kind == 21:
                        count = int(sp.dafgda(handle, last, last)[0])
                        end_times = last - 2 - count // 100
                        times = sp.dafgda(handle, end_times - count + 1, end_times)
                        for t in times:
                            for near in (math.nextafter(t, -math.inf), t, math.nextafter(t, math.inf)):
                                if bounds[0] <= near <= bounds[1]:
                                    epochs.add(float(near))
                    for et in sorted(epochs):
                        # Use the highest-priority covering descriptor at shared endpoints.
                        _, active, _ = sp.spksfs(target, et, 64)
                        _, state, actual_center = sp.spkpvn(handle, active, et)
                        assert actual_center == center
                        cases.append(dict(epochLabel=str(et), target=target, observer=center, frame=frame,
                                          et=et, state=state.tolist()))
            finally:
                sp.dafcls(handle)
    finally:
        sp.kclear()
    assert cases
    with tempfile.TemporaryDirectory() as directory:
        reference = Path(directory) / "reference.json"
        reference.write_text(json.dumps(dict(kernelSha256=digest, cases=cases), allow_nan=False), encoding="utf-8")
        subprocess.run(["dotnet", str(VALIDATION), "--spk-oracle", str(path), str(reference)], check=True)


def interpolation_windows(directory):
    # Non-polynomial samples distinguish the window chosen on either side of a tie.
    for kind, degree in ((8, 2), (8, 3), (13, 3), (13, 5)):
        path = directory / f"window-{kind}-{degree}.bsp"
        times = [float(i if kind == 8 else i + (i // 3)) for i in range(13)]
        samples = [[1000 + axis + math.sin(t * (axis + 1)) for axis in range(6)] for t in times]
        handle = sp.spkopn(str(path), "interpolation window", 0)
        try:
            arguments = (handle, 99991, 0, "J2000", times[0], times[-1], "window", degree, len(times), samples)
            if kind == 8:
                sp.spkw08(*arguments, times[0], 1.)
            else:
                sp.spkw13(*arguments, times)
        finally:
            sp.spkcls(handle)
        midpoints = [(left + right) / 2 for left, right in zip(times, times[1:])]
        extra = [near for t in times + midpoints for near in (math.nextafter(t, -math.inf), t,
                 math.nextafter(t, math.inf)) if times[0] <= near <= times[-1]]
        compare(dict(path=path, type=kind, extraEpochs=extra, sha256=hashlib.sha256(path.read_bytes()).hexdigest()))


def fifth_iteration(directory):
    path = directory / "fifth-iteration.bsp"
    c = sp.clight()
    epochs = [(90004, 0., 1., 1.8e-4), (90006, 100000., 2., 0.003)]
    handle = sp.spkopn(str(path), "fifth light-time iteration", 0)
    try:
        for target, et, width, ratio in epochs:
            speed = c * ratio
            sp.spkw08(handle, target, 0, "J2000", et - width, et, "fifth", 1, 2,
                      [[c * (1 - width * ratio), 0, 0, speed, 0, 0], [c, 0, 0, speed, 0, 0]], et - width, width)
    finally:
        sp.spkcls(handle)
    sp.furnsh(str(path))
    try:
        cases = []
        for target, et, _, _ in epochs:
            state, _ = sp.spkez(target, et, "J2000", "CN", 0)
            # At ET 100000 an early fourth return differs within the ordinary relative tolerance.
            cases.append(dict(epochLabel="fifth", target=target, observer=0, et=et, correction="CN",
                              state=state.tolist(), exactPosition=True))
    finally:
        sp.kclear()
    reference = directory / "fifth-reference.json"
    reference.write_text(json.dumps(dict(kernelSha256=hashlib.sha256(path.read_bytes()).hexdigest().upper(),
                                         cases=cases)), encoding="utf-8")
    subprocess.run(["dotnet", str(VALIDATION), "--spk-oracle", str(path), str(reference)], check=True)


def small_stellar_angle(directory):
    path = directory / "near-parallel.bsp"
    handle = sp.spkopn(str(path), "small nonzero aberration", 0)
    try:
        for target in (70100, 70101):
            rows = []
            for t in range(-120, 121, 20):
                if target == 70100:
                    rows.append([30*t, 0.0002*t*t, 0.001*t, 30, 0.0004*t, 0.001])
                else:
                    rows.append([3000000+10*t, 0.4*t+3.1, 2.3+0.1*t, 10, 0.4, 0.1])
            sp.spkw08(handle, target, 0, "J2000", -120, 120, str(target), 3, len(rows), rows, -120, 20)
    finally:
        sp.spkcls(handle)
    sp.furnsh(str(path))
    try:
        relative, _ = sp.spkez(70101, 0., "J2000", "LT", 70100)
        observer, _ = sp.spkez(70100, 0., "J2000", "NONE", 0)
        transverse = sp.vnorm(sp.vperp(observer[3:], relative[:3])) / sp.clight()
        assert 0 < transverse < 1e-6
        apparent, _ = sp.spkez(70101, 0., "J2000", "LT+S", 70100)
        assert any(apparent[3:] != relative[3:])
    finally:
        sp.kclear()
    compare(dict(path=path, reception=True, pairs=[(70101, 70100)], epochs=[-30.2, 0., 4., 28.734],
                 sha256=hashlib.sha256(path.read_bytes()).hexdigest()))

if __name__ == "__main__":
    assert sp.tkvrsn("TOOLKIT") == "CSPICE_N0067"
    for item in json.loads(Path(sys.argv[1]).read_text(encoding="utf-8")):
        compare(item)
    with tempfile.TemporaryDirectory() as directory:
        interpolation_windows(Path(directory))
        small_stellar_angle(Path(directory))
        fifth_iteration(Path(directory))
