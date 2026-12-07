"""Compare every complete orientation model in a pinned text PCK against N0067."""
import hashlib
import json
import math
from pathlib import Path
import re
import subprocess
import sys
import tempfile

import spiceypy as sp
from group_three_spk_oracle import VALIDATION


def compare(path, pin, *, real=True):
    path = Path(path).resolve()
    assert hashlib.sha256(path.read_bytes()).hexdigest().upper() == pin.upper()
    sp.kclear()
    sp.furnsh(str(path))
    try:
        bodies = sorted(int(re.fullmatch(r"BODY(-?\d+)_POLE_RA", name)[1])
                        for name in sp.gnpool("BODY*_POLE_RA", 0, 1000))
        cases = []
        for body in bodies:
            assert sp.bodfnd(body, "POLE_DEC") and sp.bodfnd(body, "PM"), body
            for et in (-86400.5, 0., 123456791.123, 705844800.):
                matrix = sp.tipbod("J2000", body, et)
                cases.append(dict(body=body, et=et, forward=matrix.ravel().tolist(),
                                  inverse=sp.invert(matrix).ravel().tolist()))
        if real:
            assert {199, 301, 399, 499, 599, 899} <= set(bodies)
        else:
            assert bodies == [399]
    finally:
        sp.kclear()
    with tempfile.TemporaryDirectory() as directory:
        reference = Path(directory) / "iau.json"
        reference.write_text(json.dumps(dict(sha256=pin.upper(), cases=cases,
                                             maxRowDistance=1e-9 if real else 1e-12), allow_nan=False), encoding="utf-8")
        subprocess.run(["dotnet", VALIDATION, "--iau-oracle", path, reference], check=True)


def synthetic(directory):
    secular = ("KPL/PCK\n\\begindata\nBODY399_POLE_RA = ( 10 2 )\nBODY399_POLE_DEC = ( 50 3 )\n"
               "BODY399_PM = ( 30 125 )\nBODY399_NUT_PREC_PM = ( 2 )\n"
               "BODY3_MAX_PHASE_DEGREE = 3\nBODY3_NUT_PREC_ANGLES = ( 40 3 4 5 )\n")
    for spelling in ("CONSTANTS", "CONSTS"):
        path = directory / (spelling + ".tpc")
        path.write_text(secular + f"BODY3_{spelling}_JED_EPOCH = 2452000.25\n", encoding="ascii")
        compare(path, hashlib.sha256(path.read_bytes()).hexdigest(), real=False)

    both = directory / "both.tpc"
    both.write_text(secular + "BODY3_CONSTS_JED_EPOCH = 2452000.25\n"
                    "BODY3_CONSTANTS_JED_EPOCH = 2452000.25\n", encoding="ascii")
    sp.furnsh(str(both))
    try:
        try:
            sp.tipbod("J2000", 399, 0.)
        except sp.utils.exceptions.SpiceyError as error:
            assert error.short == "SPICE(COMPETINGEPOCHSPEC)"
        else:
            raise AssertionError("Both epoch names were accepted")
    finally:
        sp.kclear()

    # Both issuers convert W to radians first. The old fmod and f2c d_mod round differently.
    path = directory / "meridian.tpc"
    path.write_text("KPL/PCK\n\\begindata\nBODY399_POLE_RA = -90\nBODY399_POLE_DEC = 90\n"
                    "BODY399_PM = 1000000000013\n", encoding="ascii")
    sp.furnsh(str(path))
    try:
        matrix = sp.tipbod("J2000", 399, 0.)
        w = 1000000000013 * sp.rpd()
        old = sp.rotate(math.fmod(w, sp.twopi()), 3)
        reduced = sp.rotate(w - math.trunc(w / sp.twopi()) * sp.twopi(), 3)
        assert abs(old - reduced).max() > 1e-12
        assert abs(matrix - reduced).max() <= 1e-12 < abs(matrix - old).max()
    finally:
        sp.kclear()
    compare(path, hashlib.sha256(path.read_bytes()).hexdigest(), real=False)


if __name__ == "__main__":
    assert sp.tkvrsn("TOOLKIT") == "CSPICE_N0067"
    compare(*sys.argv[1:])
    with tempfile.TemporaryDirectory() as directory:
        synthetic(Path(directory))
