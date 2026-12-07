"""Verify DB replay with an issuing N0067 library and, optionally, a second N0067 build."""
import copy
import hashlib
import os
import sys
import tempfile
from pathlib import Path
from unittest.mock import patch

from db_cli_smoke import HERE, LIMIT, command, pin_member, register
from ephemeris_cli_smoke import linear_spk


def main(library, other_library=None):
    library = Path(library).resolve(strict=True)
    expected_identity = dict(toolkitVersion="CSPICE_N0067", librarySha256=hashlib.sha256(library.read_bytes()).hexdigest().upper())
    utc = "2000-01-01T11:58:55.816Z"
    start, end = "1999-12-31T00:00:00Z", "2000-01-02T00:00:00Z"
    with tempfile.TemporaryDirectory(prefix="spice-cspice-cli-") as directory:
        root = Path(directory)
        store = root / "store"
        kernel = linear_spk()
        # N0067 verifies the DAF FTP transmission marker when it sees LTL-IEEE.
        marker = bytes.fromhex("46 54 50 53 54 52 3a 0d 3a 0a 3a 0d 0a 3a 0d 00 3a 81 3a 10 ce 3a 45 4e 44 46 54 50")
        kernel[699:699 + len(marker)] = marker
        spk = root / "linear.bsp"
        spk.write_bytes(kernel)
        members = []
        for role, path in (("spk", spk), ("lsk", HERE / "Fixtures/naif0012.tls")):
            members.append(pin_member(store, role, path, f"https://example.org/{role}",
                                      hashlib.sha256(path.read_bytes()).hexdigest(), start, end))
        selection, _ = register(store, "native-test", members, utc)
        sample = dict(targetNaifId=301, observerNaifId=399, frameNaifId=1, epochUtc=utc)
        options = dict(engine="Cspice", dispatch="Direct", maxDegreeOfParallelism=1, chunkSize=1, failurePolicy="StrictFailClosed")
        request = dict(selection, samples=[sample, dict(sample, targetNaifId=399, observerNaifId=301)], engineOptions=options)
        with patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(library)}):
            reply = command("db-spk-batch", store, LIMIT, data=request)
            series = reply["result"]["spkSeries"]
            assert series["provenance"]["cspice"] == expected_identity
            archive = reply["replay"]
            assert archive["provenance"]["cspice"] == expected_identity
            assert list(state["velocityKmPerSecond"] for state in series["states"]) == [
                dict(x=.125, y=.25, z=.375), dict(x=-.125, y=-.25, z=-.375)]
            assert command("db-calculation-replay", data=archive)["matchesRecordedOutput"]
            altered = copy.deepcopy(archive)
            altered["provenance"]["cspice"]["librarySha256"] = "0" * 64
            command("db-calculation-replay", data=altered, error="ReplayEnvironmentMismatch")
        invalid_library = root / "invalid.dll"
        invalid_library.write_bytes(b"not a native shared library")
        with patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(invalid_library)}):
            command("db-spk-batch", store, LIMIT, data=request, error="Spk/CspiceLibraryLoadFailed")
            command("db-calculation-replay", data=archive, error="ReplayEnvironmentMismatch")
        if other_library is not None:
            with patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(Path(other_library).resolve(strict=True))}):
                other = command("db-spk-batch", store, LIMIT, data=request)["replay"]["provenance"]["cspice"]
                assert other["toolkitVersion"] == expected_identity["toolkitVersion"] and other != expected_identity
                command("db-calculation-replay", data=archive, error="ReplayEnvironmentMismatch")
        with patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(root / "absent")}):
            command("db-spk-batch", store, LIMIT, data=request, error="Spk/CspiceLibraryNotFound")
            command("db-calculation-replay", data=archive, error="Spk/CspiceLibraryNotFound")
            for engine in ("Meridian", "Geodesic"):
                request["engineOptions"]["engine"] = engine
                managed = command("db-spk-batch", store, LIMIT, data=request)
                assert "cspice" not in managed["result"]["spkSeries"]["provenance"]
    print("PASS  CSPICE CLI DB SPK states, replay identity, missing library and both managed routes")


if __name__ == "__main__":
    main(*sys.argv[1:])
