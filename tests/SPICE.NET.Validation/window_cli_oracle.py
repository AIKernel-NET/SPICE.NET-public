"""Verify the managed window CLI with a separate N0067 library, after a Release build."""
import copy
import math
import random
import struct

import spiceypy as spice
from spiceypy.utils.support_types import SPICEDOUBLE_CELL
from sgp4_cli_smoke import invoke


def native_window(intervals):
    cell = SPICEDOUBLE_CELL(2 * len(intervals) + 2)
    for start, end in intervals:
        spice.wninsd(start, end, cell)
    return cell


def rows(intervals):
    return [dict(start=a, end=b) for a, b in intervals]


def bits(values):
    return b"".join(struct.pack(">d", x) for x in values)


def main():
    assert spice.tkvrsn("TOOLKIT") == "CSPICE_N0067"
    near_one = math.nextafter(1.0, math.inf)
    cases = [
        ([], []), ([(0, 10)], [(2, 4)]), ([(0, 2)], [(1, 1)]),
        ([(1, 1)], [(1, 1)]), ([(3, 4), (0, 1), (1, 3)], [(4, 5)]),
        ([(0, 1), (near_one, 2)], [(1, near_one)]),
    ]
    rng = random.Random(440)
    for _ in range(10):
        def intervals():
            return [sorted((rng.randrange(-12, 13), rng.randrange(-12, 13))) for _ in range(rng.randrange(5))]
        cases.append((intervals(), intervals()))
    operations = {"Union": spice.wnunid, "Intersection": spice.wnintd, "Difference": spice.wndifd}
    for left, right in cases:
        a, b = native_window(left), native_window(right)
        request = dict(left=rows(left), right=rows(right))
        for op, function in operations.items():
            result = invoke("window-evaluate", data=dict(request, operation=op))
            endpoints = [row[field] for row in result["intervals"] for field in ("start", "end")]
            assert bits(endpoints) == bits(function(a, b)), (op, left, right, endpoints)
        inclusion = invoke("window-evaluate", data=dict(request, operation="Contains"))
        assert inclusion["included"] == bool(spice.wnreld(b, "<=", a))
    record = invoke("window-evaluate", data=dict(operation="Difference", left=rows([(0, 10)]), right=rows([(2, 4)])))["replay"]
    verified = invoke("window-replay", data=record)
    assert verified["matchesRecordedOutput"] and verified["intervals"] == rows([(0, 2), (4, 10)])
    changed = copy.deepcopy(record)
    changed["request"]["right"][0]["start"] = 3
    invoke("window-replay", data=changed, expected="ReplayMismatch")
    invoke("window-evaluate", data=dict(operation="Union", left=rows([(1, -1)]), right=[]), expected="InvalidWindow")
    invoke("window-evaluate", data=dict(operation="Difference", left=[], right=[dict(start=0)]), expected="InvalidJson")
    print(f"PASS  {len(cases) * 4} managed window CLI / N0067 comparisons, replay and invalid input")


if __name__ == "__main__":
    main()
