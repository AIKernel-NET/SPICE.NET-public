# SGP4 propagation of TLE mean elements

`Sgp4Propagator.Propagate` takes a parsed TLE, an explicit `Wgs72` or `Wgs84` constant set, and elapsed minutes from the TLE epoch. The epoch uses a UTC calendar day of 1,440 nominal minutes, the convention of the published SGP4 driver. The result is a geocentric TEME position in kilometres and a TEME velocity in kilometres per second. Each call initializes its own working record. In particular, the mutable resonance integrator carries no history between evaluations.

The implementation uses the Vallado algorithm from the aholinch port at commit `552cb148`, including un-Kozai recovery of mean motion, method selection at a recovered period of 225 minutes (equality selects deep space), lunar/solar periodic terms, and the deep-space resonance equations. Provenance identifies the port revision, SPICE.NET algorithm version, constant set and version, operation mode and actual branch. The port uses C++ signed remainder for angle reduction. [Vallado et al., AIAA 2006-6753](https://celestrak.org/publications/AIAA/2006-6753/) · [Pinned source and license](https://github.com/aholinch/sgp4/tree/552cb1489a52c3023ae70cb6c7e239e84c5950fe)

SPICE.NET selects operation mode `a` for low-inclination Lyddane node handling. The pinned `initl` sets Greenwich sidereal time using Vallado's `gstime` in both modes. The resulting provenance is `AFSPC-dpper/Vallado-gstime`. The official source archive (SHA-256 `3642043b706c76be87cf012db3f22e04da6b80498d00f515e51879e0ffadc115`) assigns `gstime_SGP4` in its C++ `initl` at line 1273. In its test driver, line 127 reads the selected mode and line 326 selects `a` for a separate demonstration. [Official source archive](https://celestrak.org/publications/AIAA/2006-6753/AIAA-2006-6753.zip) · [Pinned implementation of initl](https://github.com/aholinch/sgp4/blob/552cb1489a52c3023ae70cb6c7e239e84c5950fe/src/c/SGP4.c#L1048-L1066)

The two catalog fields are compared using a five-character canonical identifier. Numeric fields accept leading spaces or zeros. Alpha-5 retains its letter. Epoch day 000 denotes the previous December 31, so `98000.50000000` denotes noon UTC on 1997-12-31. [Kelso's TLE format and epoch convention](https://celestrak.org/columns/v04n03/)

Propagation failures carry a reason and return no state. The numerical work limit is 16,384 deep-space integration increments of 720 minutes. Requests beyond ±11,796,480 minutes are refused before any integration. The physical validity interval of a TLE and operational error tolerances remain open.

The Kepler iteration allows ten updates, using Vallado's threshold of 10⁻¹² rad. If the last update still exceeds the threshold, the solver checks the implied next correction at the final estimate. A finite correction outside the threshold returns `Sgp4KeplerIterationLimit`. A nonfinite correction returns `Sgp4NumericalRange`. Both failures suppress the state. This fail-closed condition is part of the version 2 computation contract.

## Verification scope

The validation fixture preserves both original 69-character TLE records and the additional sampling schedule in the published verification file. The parser takes the original 69 columns. The test compares the three-dimensional Euclidean position and velocity differences using the published digits in `tcppver.out`. Its regression limits are 0.000001 km and 0.00000001 km/s. The original checksum-invalid synthetic entries 33333, 33334 and 33335 are required to fail parsing. Their 79 rows contribute no states to the accuracy calculation. The source TLE file also matches the TLE in the official CelesTrak ZIP. [Input and output fixtures](https://github.com/aholinch/sgp4/tree/552cb1489a52c3023ae70cb6c7e239e84c5950fe/data) · [Official material](https://celestrak.org/publications/AIAA/2006-6753/)

SHA-256 of the byte-preserved test assets

| File | SHA-256 |
| --- | --- |
| `SGP4-VER.TLE` | `d246d1d9d768ace445a38a965713fa9ba52d80fd8a41a0502ff83d7acffe2881` |
| `tcppver.out` | `5e32cfd749c71334d7792b5af268f3c2aead2cea0f264fd690c4def4732e61d9` |

The WGS-84 regression uses a separate published C++ position for Vanguard at 309.67110720001529 minutes. The WGS-72 verification suite includes positive and negative offsets, low inclination, drag, high eccentricity, synchronous resonance, half-day resonance and a sparse long-duration case for catalog 20413. WGS-84 velocity and deep-space accuracy remain outside the measured reference coverage. No general floating-point error bound or guarantee against observed trajectories follows from these tests. [WGS-84 comparison values](https://github.com/brandon-rhodes/python-sgp4/blob/master/sgp4/tests.py)
