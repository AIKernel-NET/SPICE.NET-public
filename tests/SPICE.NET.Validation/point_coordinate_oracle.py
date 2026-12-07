"""Compare point conversions with N0067, including SPICE.NET's output conventions."""
import hashlib
import math
import struct

import spiceypy as spice
from sgp4_cli_smoke import invoke


FIELDS = {
    "Rectangular": ("x", "y", "z"),
    "Latitudinal": ("radius", "longitudeRad", "latitudeRad"),
    "Cylindrical": ("radiusFromAxis", "longitudeRad", "z"),
    "Spherical": ("radius", "colatitudeRad", "longitudeRad"),
}

ROUTES = {
    "Rectangular": {"Latitudinal": spice.reclat, "Cylindrical": spice.reccyl, "Spherical": spice.recsph},
    "Latitudinal": {"Rectangular": spice.latrec, "Cylindrical": spice.latcyl, "Spherical": spice.latsph},
    "Cylindrical": {"Rectangular": spice.cylrec, "Latitudinal": spice.cyllat, "Spherical": spice.cylsph},
    "Spherical": {"Rectangular": spice.sphrec, "Latitudinal": spice.sphlat, "Cylindrical": spice.sphcyl},
}


def check_conventions():
    half_pi = math.pi / 2
    # Inputs and expected output use the component order in FIELDS.
    cases = [
        ("Spherical", (1., 1e-20, 1.2), "Latitudinal", (1., 0., half_pi)),
        ("Latitudinal", (1., 1.2, math.nextafter(-half_pi, 0.)), "Spherical", (1., math.pi, 0.)),
        ("Rectangular", (0., 1e-20, 1.), "Latitudinal", (1., 0., half_pi)),
        ("Cylindrical", (1e-20, 1., -1.), "Spherical", (1., math.pi, 0.)),
        ("Rectangular", (-1., 0., 0.), "Latitudinal", (1., math.pi, 0.)),
        ("Rectangular", (-1., -0., -0.), "Latitudinal", (1., math.pi, 0.)),
        ("Rectangular", (-1., -0., -0.), "Spherical", (1., half_pi, math.pi)),
        ("Spherical", (0., 2., 0.), "Rectangular", (0., 0., 0.)),
        ("Latitudinal", (0., 0., -1.), "Cylindrical", (0., 0., 0.)),
    ]
    max_distance = 0.
    native_pole_longitudes = []
    for source, values, target, canonical in cases:
        point = dict(system=source, **dict(zip(FIELDS[source], values)))
        native = ROUTES[source][target](values) if source == "Rectangular" else ROUTES[source][target](*values)
        reply = invoke("coordinate-convert", data=dict(point=point, target=target))
        wire = reply["point"]
        actual = tuple(wire[field] for field in FIELDS[target])
        assert wire["system"] == target and actual == canonical, (point, target, actual, canonical)
        # JSON parsers may read '-0' as integer zero. The Replay digest checks the actual binary64 sign.
        expected_hash = hashlib.sha256(struct.pack(">i3d", list(FIELDS).index(target), *canonical)).hexdigest().upper()
        assert reply["replay"]["expectedOutputSha256"] == expected_hash, (point, target, expected_hash)
        again = invoke("coordinate-convert", data=dict(point=wire, target=target))
        assert again["point"] == wire and again["replay"]["expectedOutputSha256"] == expected_hash

        if target == "Latitudinal" and abs(canonical[2]) == half_pi:
            assert native[2] == canonical[2] and native[1] != 0.
            native_pole_longitudes.append(float(native[1]))
        if target == "Spherical" and canonical[1] in (0., math.pi):
            assert native[1] == canonical[1] and native[2] != 0.
            native_pole_longitudes.append(float(native[2]))
        # Compare in a common physical representation; all nonzero boundary positions have unit radius.
        source_xyz = values if source == "Rectangular" else ROUTES[source]["Rectangular"](*values)
        result_xyz = actual if target == "Rectangular" else ROUTES[target]["Rectangular"](*actual)
        distance = math.dist(source_xyz, result_xyz)
        assert distance <= 5e-16, (point, target, native, actual, distance)
        max_distance = max(max_distance, distance)
    print(f"PASS  {len(cases)} canonical outputs, independent hashes and same-representation conversions; "
          f"N0067 longitudes at rounded poles {native_pole_longitudes} rad, SPICE.NET +0; "
          f"max Cartesian distance at unit radius or origin {max_distance:.9g}")


def main():
    assert spice.tkvrsn("TOOLKIT") == "CSPICE_N0067"
    max_length = max_angle = 0.0
    count = 0
    for xyz in [(3., 4., 12.), (3., -4., 12.), (-3., -4., -12.), (-2.5, 1.25, -0.125)]:
        for source, routes in ROUTES.items():
            values = xyz if source == "Rectangular" else ROUTES["Rectangular"][source](xyz)
            point = dict(system=source, **dict(zip(FIELDS[source], values)))
            for target, function in routes.items():
                expected = function(xyz) if source == "Rectangular" else function(*values)
                result = invoke("coordinate-convert", data=dict(point=point, target=target))["point"]
                assert result["system"] == target
                for field, reference in zip(FIELDS[target], expected):
                    delta = result[field] - reference
                    if field == "longitudeRad":
                        # Direct CSPICE routes can retain the input's longitude branch.
                        delta = math.remainder(delta, math.tau)
                    if field.endswith("Rad"):
                        max_angle = max(max_angle, abs(delta))
                        assert abs(delta) <= 3e-15, (source, target, field, delta)
                    else:
                        max_length = max(max_length, abs(delta))
                        assert abs(delta) <= 1e-14, (source, target, field, delta)
                count += 1
    print(f"PASS  {count} managed point-coordinate CLI / N0067 comparisons, "
          f"max |length delta| {max_length:.9g}, max |angle delta| {max_angle:.9g} rad")
    check_conventions()


if __name__ == "__main__":
    main()
