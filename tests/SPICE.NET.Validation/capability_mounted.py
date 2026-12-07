"""Compare a mounted capability against the CLI on the host runtime and reproduce every success."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import subprocess
import tempfile


CALLER_HASH = "a" * 64


def decode(data):
    return json.loads(data, parse_int=lambda token: -0.0 if token == "-0" else int(token))


def run(command, data=None, status=0):
    result = subprocess.run(command, input=json.dumps(data).encode(), capture_output=True)
    if result.returncode != status:
        raise AssertionError((command[:5], result.returncode, result.stderr[-800:], result.stdout[:500]))
    return decode(result.stdout)


def value(reply, operation):
    if operation == "spice.coordinates":
        return reply["point"]
    if operation == "spice.window":
        return {name: reply[name] for name in ("intervals", "included")}
    return reply["value" if operation in ("spice.sclk", "spice.pck") else "result"]


def replay_digest(response):
    # Hash the emitted UTF-8 token, preserving number spellings, escapes and signed zero.
    prefix = '{"schemaVersion":1,"result":'
    separator = ',"replay":'
    assert response.startswith(prefix)
    _, end = json.JSONDecoder().raw_decode(response, len(prefix))
    assert response.startswith(separator, end) and response.endswith("}")
    return hashlib.sha256(response[end + len(separator):-1].encode("utf-8")).hexdigest()


def mounted_command(args, path, config):
    return ["dotnet", args.monolith, "packages", "invoke", args.mount, path,
            "--vfs-root=" + str(args.vfs), "--config-root=" + str(config)]


def host_boundaries(args, directory, path):
    window = json.dumps(dict(operation="Intersection", left=[], right=[]))
    call = dict(InvocationId="host-boundary", CapabilityId="spice.net", Operation="spice.unknown",
                Arguments=dict(request=window), InputHash=None, ReplayLogHash=CALLER_HASH, Metadata={})
    path.write_text(json.dumps(call), encoding="utf-8")
    host_failure = run(mounted_command(args, path, args.config), status=1)
    assert not host_failure["Succeeded"] and host_failure["ErrorCode"] == "OPERATION_UNAVAILABLE"
    assert host_failure["ReplayLogHash"] == CALLER_HASH and host_failure["OutputHash"] is None
    print("PASS host refusal retains caller hash", flush=True)

    # An independent policy file for the same verified mount grants no calculation permission.
    grants = json.loads((args.config / "packages.policy.json").read_bytes())
    grant, = [g for g in grants if g["Mount"] == args.mount]
    denied = directory / "no-permission"
    denied.mkdir()
    (denied / "packages.policy.json").write_text(json.dumps([dict(grant, Permissions=[])]), encoding="utf-8")
    call["Operation"] = "spice.window"
    path.write_text(json.dumps(call), encoding="utf-8")
    refusal = subprocess.run(mounted_command(args, path, denied), capture_output=True)
    assert refusal.returncode == 1 and b"PolicyDenied" in refusal.stderr and not refusal.stdout.strip(), (
        refusal.returncode, refusal.stderr[:500], refusal.stdout[:500])
    print("PASS host rejects mount without spice.calculate before module invocation", flush=True)


def check(args, directory):
    cli = ["dotnet", "exec", "--fx-version", args.runtime, args.cli]
    declared = set(json.loads(args.rom.read_bytes())["ProvidedOperations"])
    tested = set()
    path = directory / "request.json"
    mount_command = mounted_command(args, path, args.config)
    for case in json.loads(args.cases.read_bytes()):
        op, data = case["operation"], case["request"]
        deltas = {}
        call = dict(InvocationId=case["name"], CapabilityId="spice.net", Operation=op,
                    Arguments=dict(request=json.dumps(data)), InputHash=None, ReplayLogHash=None, Metadata={})
        path.write_text(json.dumps(call), encoding="utf-8")
        status = 1 if "error" in case else 0
        result = run(mount_command, status=status)
        call["ReplayLogHash"] = CALLER_HASH
        path.write_text(json.dumps(call), encoding="utf-8")
        with_caller_hash = run(mount_command, status=status)
        assert with_caller_hash == result, case["name"]
        assert result["InvocationId"] == case["name"] and result["CapabilityId"] == "spice.net"
        if "error" in case:
            assert not result["Succeeded"] and result["ErrorCode"] == case["error"], (case["name"], result)
            assert "response" not in result["Metadata"] and result["OutputHash"] is None
            assert result["ReplayLogHash"] is None and result["ErrorMessage"] is None
        else:
            tested.add(op)
            response = result["Metadata"]["response"]
            assert result["Succeeded"] and hashlib.sha256(response.encode()).hexdigest() == result["OutputHash"]
            assert result["ReplayLogHash"] == replay_digest(response) != CALLER_HASH
            body = decode(response)
            command, replay = case["cli"], case["replay"]
            flags = [os.environ["SPICENET_DB_ROOT"], str(64 << 20)] if command.startswith("db-") else []
            if command in ("db-time", "db-frame", "db-spk"):
                data = {**{k: v for k, v in data.items() if k != "query"}, **data["query"]}
            expected = value(run([*cli, command, *flags], data), op)
            reproduced = value(run([*cli, replay], body["replay"]), op)
            # Comparing the canonical JSON also distinguishes positive and negative zero.
            encode = lambda x: json.dumps(x, sort_keys=True, allow_nan=False)
            assert encode(body["result"]) == encode(expected) == encode(reproduced), case["name"]
            for reference in case.get("reference", []):
                actual = body["result"]
                for key in reference["path"]:
                    actual = actual[key]
                if reference["path"] == ["time", "nanoseconds"]:
                    actual = int(actual) + body["result"]["time"]["picosecondRemainder"] / 1000
                group = ".".join(str(k) for k in reference["path"][:-1]) or "value"
                delta = abs(float(actual) - reference["value"])
                deltas[group] = max(deltas.get(group, 0), delta)
                assert math.isclose(float(actual), reference["value"], rel_tol=reference["rtol"],
                                    abs_tol=reference["atol"]), (case["name"], reference, actual)
        print("PASS", case["name"], json.dumps(deltas, sort_keys=True), flush=True)
    assert declared == tested, (declared, tested)
    host_boundaries(args, directory, path)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("monolith", "vfs", "config", "cli", "rom", "cases"):
        parser.add_argument("--" + name, required=True, type=Path)
    parser.add_argument("--runtime", required=True)
    parser.add_argument("--mount", default="/spice")
    with tempfile.TemporaryDirectory() as work:
        check(parser.parse_args(), Path(work))
