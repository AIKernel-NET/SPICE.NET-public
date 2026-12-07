"""Generate signed geometric J2000 states from an independent NAIF CSPICE library."""

import argparse
import hashlib
import json
import math
import struct
from pathlib import Path

import spiceypy as spice


DE440S_SHA256 = "C1C7FEEAB882263FC493A9D5A5B2DDD71B54826CDF65D8D17A76126B260A49F2"


def write_formal_states(output, kernel_digest):
    toolkit = spice.tkvrsn("TOOLKIT")
    if toolkit != "CSPICE_N0067" or spice.__version__ != "8.4.0":
        raise ValueError(f"The formal reference requires CSPICE_N0067 and SpiceyPy 8.4.0, got {toolkit} and {spice.__version__}.")

    row = struct.Struct("<6d")
    states = bytearray()
    for epoch in range(10_000):
        et = epoch * 3600.0
        for target, observer in [(301, 399), (399, 301)]:
            state, _ = spice.spkgeo(target, et, "J2000", observer)
            if not all(math.isfinite(component) for component in state):
                raise ValueError(f"Nonfinite state for {target} relative to {observer} at ET {et}.")
            states.extend(row.pack(*state))

    with output.open("xb") as destination:
        destination.write(states)
    print(f"{toolkit} / SpiceyPy {spice.__version__}; kernel SHA-256 {kernel_digest}; "
          f"{len(states) // row.size} states; {len(states)} bytes; "
          f"state SHA-256 {hashlib.sha256(states).hexdigest().upper()}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("kernel", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--formal", action="store_true",
                        help="write the pinned DE440s Earth–Moon cohort as little-endian binary64 state rows")
    args = parser.parse_args()
    with args.kernel.open("rb") as source:
        digest = hashlib.file_digest(source, "sha256").hexdigest().upper()
    if args.formal and digest != DE440S_SHA256:
        parser.error("The formal reference requires the pinned DE440s kernel.")
    spice.furnsh(str(args.kernel))
    try:
        if args.formal:
            write_formal_states(args.output, digest)
            return
        # Locate a real lunar Chebyshev boundary near J2000 from the actual DAF directory.
        handle, descriptor, name = spice.spksfs(301, 0.0, 41)
        coverage, fields = spice.dafus(descriptor, 2, 6)
        if fields[3] != 2:
            raise ValueError("Expected a lunar Type 2 segment.")
        final_word = int(fields[5])
        initial, interval, _, _ = spice.dafgda(handle, final_word - 3, final_word)
        boundary = float(initial + (math.floor(-initial / interval) + 1) * interval)
        epochs = {"j2000": 0.0, "day-after": 86400.0,
                  "before-record-boundary": math.nextafter(boundary, -math.inf), "record-boundary": boundary,
                  "after-record-boundary": math.nextafter(boundary, math.inf),
                  "coverage-start": float(coverage[0]), "coverage-end": float(coverage[1])}
        cases = []
        for target, observer in [(301, 399), (399, 301), (399, 0), (301, 0), (4, 399)]:
            for label, et in epochs.items():
                state, _ = spice.spkgeo(target, et, "J2000", observer)
                cases.append(dict(target=target, observer=observer, et=et, epochLabel=label, state=state.tolist()))
        reference = dict(kernelSha256=digest, toolkit=spice.tkvrsn("TOOLKIT"), spiceypy=spice.__version__,
                         lunarSegment=name, lunarRecordBoundary=boundary, cases=cases)
        with args.output.open("x", encoding="utf-8") as destination:
            json.dump(reference, destination, allow_nan=False, indent=2)
        print(f"{reference['toolkit']} / SpiceyPy {spice.__version__}; {len(cases)} states; ET {epochs}")
    finally:
        spice.kclear()


if __name__ == "__main__":
    main()
