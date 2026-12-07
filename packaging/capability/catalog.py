"""Create the AIKernel product ZIP and unsigned catalog from the packed NuGet module."""
import argparse
import hashlib
import json
from pathlib import Path
from urllib.parse import urlsplit
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


def digest(data):
    return hashlib.sha256(data).hexdigest()


def build(package, destination, base_url):
    url = urlsplit(base_url)
    if url.scheme != "https" or not url.hostname or url.username or url.password or url.query or url.fragment:
        raise ValueError("expected an HTTPS catalog directory")
    destination.mkdir(parents=True, exist_ok=True)
    with ZipFile(package) as source:
        rom_bytes = source.read("capability.rom.json")
        rom = json.loads(rom_bytes)
        module = rom["ArtifactUri"]
        if rom["CapabilityId"] != "spice.net" or digest(source.read(module)) != rom["ArtifactHash"]:
            raise ValueError("implementation does not match SPICE.NET ROM")
        version = rom["Version"]
        if version != "0.1.0":
            raise ValueError("unexpected release version")
        product = destination / f"SPICE.NET.Capability.{version}.zip"
        entries = ["capability.rom.json", module, "README.md", "NOTICE", "LICENSE"]
        entries.extend(name for name in source.namelist() if name.startswith("licenses/"))
        with ZipFile(product, "w") as target:
            for name in sorted(entries):
                target.writestr(ZipInfo(name), source.read(name), compress_type=ZIP_DEFLATED)
    content = product.read_bytes()
    artifact = dict(url=base_url.rstrip("/") + "/" + product.name, format="zip",
                    sizeBytes=len(content), sha256=digest(content))
    release = dict(version=version, dependencies=[], artifact=artifact)
    catalog = dict(schemaVersion=1, catalogVersion=f"spice-{version}-{artifact['sha256'][:12]}",
                   packages=[dict(id="SPICE.NET.Capability", versions=[release])])
    (destination / "catalog.json").write_text(json.dumps(catalog, indent=2) + "\n", encoding="utf-8")
    print(f"package {artifact['sha256']}\nROM {digest(rom_bytes)}\nimplementation {rom['ArtifactHash']}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("nupkg", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--base-url", required=True)
    args = parser.parse_args()
    build(args.nupkg, args.destination, args.base_url)
