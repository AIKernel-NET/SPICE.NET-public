"""Exercise MCP over stdio against the Capability cases, CLI, Replay and N0067 reference values."""
import argparse
import hashlib
import json
import math
import os
import subprocess
from pathlib import Path

from capability_mounted import decode, replay_digest, run, value


class Client:
    def __init__(self, server):
        self.process = subprocess.Popen(["dotnet", server], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        self.sequence = 0

    def send(self, message):
        self.process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}).encode() + b"\n")
        self.process.stdin.flush()

    def request(self, method, params):
        self.sequence += 1
        self.send(dict(id=self.sequence, method=method, params=params))
        while line := self.process.stdout.readline():
            reply = decode(line)
            if "id" not in reply:
                continue
            assert reply["id"] == self.sequence and reply["jsonrpc"] == "2.0", method
            return reply
        raise AssertionError(f"MCP server closed during {method}")

    def close(self):
        self.process.stdin.close()
        try:
            assert self.process.wait(timeout=15) == 0
        finally:
            if self.process.poll() is None:
                self.process.kill()
                self.process.wait()


def verify(args, client):
    init = client.request("initialize", dict(protocolVersion="2025-11-25", capabilities={},
                          clientInfo=dict(name="SPICE.NET.Validation", version="1")))["result"]
    assert init["protocolVersion"] == "2025-11-25" and "tools" in init["capabilities"]
    client.send(dict(method="notifications/initialized"))
    tools = client.request("tools/list", {})["result"]["tools"]
    names = [tool["name"] for tool in tools]
    rom = json.loads(args.rom.read_bytes())["ProvidedOperations"]
    assert sorted(names) == sorted(rom) and len(set(names)) == len(names)
    for tool in tools:
        assert tool["inputSchema"]["required"] == ["request"]
    def call(name, arguments):
        return client.request("tools/call", dict(name=name, arguments=arguments))
    assert "error" in call("spice.unknown", {})
    for invalid in ({}, {"request": None}, {"request": {}, "extra": 0}):
        bad = call("spice.window", invalid)["result"]
        assert bad["isError"] and decode(bad["content"][0]["text"]) == {"error": "InvalidArguments"}

    cli = ["dotnet", "exec", "--fx-version", args.runtime, args.cli]
    passed = set()
    for case in decode(args.cases.read_bytes()):
        name, request = case["operation"], case["request"]
        result = call(name, {"request": request})["result"]
        payload = result["content"][0]["text"]
        if "error" in case:
            assert result["isError"] and decode(payload) == {"error": case["error"]}, case["name"]
            assert not result.get("_meta", {}).get("replayLogHash")
        else:
            assert not result.get("isError")
            meta = result["_meta"]
            assert meta["outputHash"] == hashlib.sha256(payload.encode()).hexdigest()
            assert meta["replayLogHash"] == replay_digest(payload)
            body = decode(payload)
            command = case["cli"]
            flags = [os.environ["SPICENET_DB_ROOT"], str(64 << 20)] if command.startswith("db-") else []
            if command in ("db-time", "db-frame", "db-spk"):
                request = {**{k: v for k, v in request.items() if k != "query"}, **request["query"]}
            expected = value(run([*cli, command, *flags], request), name)
            replayed = value(run([*cli, case["replay"]], body["replay"]), name)
            canonical = lambda v: json.dumps(v, sort_keys=True, allow_nan=False)
            assert canonical(body["result"]) == canonical(expected) == canonical(replayed), case["name"]
            for ref in case.get("reference", []):
                actual = body["result"]
                for key in ref["path"]:
                    actual = actual[key]
                if ref["path"] == ["time", "nanoseconds"]:
                    actual = int(actual) + body["result"]["time"]["picosecondRemainder"] / 1000
                assert math.isclose(float(actual), ref["value"], rel_tol=ref["rtol"], abs_tol=ref["atol"]), case["name"]
            passed.add(name)
        print("PASS", case["name"], flush=True)
    assert passed == set(rom)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("server", "rom", "cases", "cli"):
        parser.add_argument("--" + key, type=Path, required=True)
    parser.add_argument("--runtime", required=True)
    arguments = parser.parse_args()
    session = Client(arguments.server)
    try:
        verify(arguments, session)
    finally:
        session.close()
