"""Opt-in regression for library-produced DB archives above the default 64 MiB, after a Release build."""
import json
import os
import subprocess
import tempfile
from pathlib import Path

from db_cli_smoke import CLI, HERE

VALIDATION = HERE / "bin/Release/net10.0/SPICE.NET.Validation.dll"
ASSETS = 64 * 1024 * 1024 + 1


def replay(command, path, wire_limit, asset_limit=None, expected=None):
    env = os.environ.copy()
    env.pop("SPICENET_MAX_REPLAY_ASSET_BYTES", None)
    env["SPICENET_MAX_REPLAY_BYTES"] = str(wire_limit)
    if asset_limit is not None:
        env["SPICENET_MAX_REPLAY_ASSET_BYTES"] = str(asset_limit)
    # Calculation success echoes the archive. Keep its output on disk and read only the envelope edges.
    with path.open("rb") as source, tempfile.TemporaryFile() as output:
        run = subprocess.run(["dotnet", CLI, command], stdin=source, stdout=output, stderr=subprocess.PIPE, env=env)
        size = output.tell()
        output.seek(0)
        if run.returncode != (2 if expected else 0):
            raise AssertionError((command, run.returncode, output.read(512), run.stderr[:512]))
        if expected:
            assert size < 4096, (command, size)
            reply = json.load(output)
            assert reply["ok"] is False and reply["error"] == expected, reply
        else:
            head = output.read(8192)
            output.seek(max(0, size - 8192))
            tail = output.read()
            assert b'"ok":true' in head and b'"matchesRecordedOutput":true' in tail, command
            if command == "db-calculation-replay":
                assert b'"frame":"TEME"' in head, command


def main():
    with tempfile.TemporaryDirectory() as root:
        directory = Path(root)
        subprocess.run(["dotnet", VALIDATION, "--write-large-db-replay-fixture", directory], check=True)
        for command, name in (("db-replay", "load.json"), ("db-calculation-replay", "calculation.json")):
            path = directory / name
            wire = path.stat().st_size
            replay(command, path, wire, expected="ReplayAssetLimitExceeded")
            replay(command, path, wire - 1, ASSETS, expected="ReplayInputLimitExceeded")
            replay(command, path, wire, ASSETS)
            print(f"PASS  {command}: {ASSETS} asset bytes, {wire} wire bytes; default and one-byte-short wire refused; exact raised limits accepted")


if __name__ == "__main__":
    main()
