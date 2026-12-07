"""Issue records with the two historical Release CLIs, then replay them with the current CLI."""
from contextlib import contextmanager
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from unittest.mock import patch

import sgp4_cli_smoke as cli
from group_three_db_oracle import MAX_BYTES, register, select


@contextmanager
def issuer(executable, library):
    with patch.object(cli, "CLI", executable), patch.dict(os.environ, {"SPICENET_CSPICE_LIBRARY": str(library)}):
        yield


def verify_spk(record, single=False):
    checked = cli.invoke("db-calculation-replay", data=record)
    assert checked["matchesRecordedOutput"] and checked["replay"] == record
    state = checked["result"]["state"] if single else checked["result"]["spkSeries"]["states"][0]
    return cli.state_bits(state)


def history(config, geometric_cli, reception_cli, geometric_library, reception_library):
    current = cli.CLI
    assets = {asset["label"]: asset for asset in json.loads(Path(config).read_text(encoding="utf-8"))}
    route = dict(engine="Cspice", dispatch="Direct", maxDegreeOfParallelism=1, chunkSize=1)
    with TemporaryDirectory() as directory:
        work = Path(directory)
        store = work / "store"
        lsk = register(store, assets["lsk"])
        for label in ("18", "19", "21"):
            asset = assets[label]
            target, observer, frame, utc = asset["query"]
            selected = select(store, "history-" + label, [lsk, register(store, asset)], utc)
            query = dict(targetNaifId=target, observerNaifId=observer, frameNaifId=frame)
            single = dict(selected, **query)
            batch = dict(selected, samples=[dict(query, epochUtc=utc)], engineOptions=route)
            if label != "21":
                with issuer(geometric_cli, geometric_library):
                    old = cli.invoke("db-spk-batch", store, MAX_BYTES, data=batch)
                    record = old["replay"]
                    bits = cli.state_bits(old["result"]["spkSeries"]["states"][0])
                    assert record["schemaVersion"] == 2 and verify_spk(record) == bits
                with issuer(current, geometric_library):
                    assert verify_spk(record) == bits
                    for request in (batch, dict(batch, correction="NONE")):
                        cli.invoke("db-spk-batch", store, MAX_BYTES, data=request, expected="Spk/UnsupportedSpkType")
                if geometric_library.read_bytes() != reception_library.read_bytes():
                    with issuer(current, reception_library):
                        cli.invoke("db-calculation-replay", data=record, expected="ReplayEnvironmentMismatch")
                print("schema 2, SPK type", label, "record and six components reproduced", flush=True)
                continue

            for mode in ("LT+S", "CN+S"):
                for is_single, command, request in ((True, "db-spk", single), (False, "db-spk-batch", batch)):
                    request = dict(request, correction=mode)
                    with issuer(reception_cli, reception_library):
                        old = cli.invoke(command, store, MAX_BYTES, data=request)
                        record = old["replay"]
                        assert record["schemaVersion"] == 3
                        assert old["result"]["algorithmVersion"].endswith("/1/" + mode.replace("+", "Plus"))
                        bits = verify_spk(record, is_single)
                    with issuer(current, reception_library):
                        assert verify_spk(record, is_single) == bits
                        fresh = cli.invoke(command, store, MAX_BYTES, data=request)
                        assert fresh["replay"]["schemaVersion"] == 4
                        assert fresh["result"]["algorithmVersion"].endswith("/2/" + mode)
                        forged = deepcopy(fresh["replay"])
                        forged["schemaVersion"] = 3
                        cli.invoke("db-calculation-replay", data=forged, expected="ReplayOutputMismatch")
                    print("schema 3", command, mode, "record and six components reproduced", flush=True)

        # An angle at which the old binary remainder and the N0067 reduction give distinct matrices.
        path = work / "meridian.tpc"
        path.write_text("KPL/PCK\n\\begindata\nBODY399_POLE_RA = -90\nBODY399_POLE_DEC = 90\n"
                        "BODY399_PM = 1000000000013\n", encoding="ascii")
        pin = dict(id="validation/meridian", version="1", source="https://example.invalid/fixtures/meridian",
                   sha256=hashlib.sha256(path.read_bytes()).hexdigest())
        member = register(store, dict(pin=pin, role="pck", path=path))
        selected = select(store, "historical-meridian", [member], "2000-01-01T12:00:00Z")
        for operation in ("J2000ToIau", "IauToJ2000"):
            request = dict(selected, selection=dict(roles=["pck"]), query=dict(operation=operation, number=0, body=399))
            with issuer(reception_cli, reception_library):
                old = cli.invoke("db-text-kernel", store, MAX_BYTES, data=request)
            record = old["replay"]
            assert record["schemaVersion"] == 4 and record["algorithmVersion"] == "meridian-iau-rotation/1"
            replayed = cli.invoke("text-kernel-replay", data=record)
            assert replayed["replay"] == record and replayed["value"] == old["value"]
            fresh = cli.invoke("db-text-kernel", store, MAX_BYTES, data=request)
            assert fresh["replay"]["schemaVersion"] == 5 and fresh["value"] != old["value"]
            print("schema 4", operation, "original matrix reproduced", flush=True)


if __name__ == "__main__":
    history(*(Path(value).resolve() for value in sys.argv[1:]))
