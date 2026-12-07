"""Create a disposable diagnostic project. Never writes to the SPICE.NET source tree."""

import argparse
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
CORE = ROOT / "src/SPICE.NET.Core"
EXPECTED = "75d278e7f84d328bee4053f9401b9acbe674a19fe45ddeea6d12feb041a4fcb2"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fresh_directory", type=Path)
    directory = parser.parse_args().fresh_directory.resolve()
    if directory.is_relative_to(ROOT):
        parser.error("choose a fresh directory outside the repository")
    source = (CORE / "SpkKernel.cs").read_text(encoding="utf-8")
    if hashlib.sha256(source.encode()).hexdigest() != EXPECTED:
        parser.error("Meridian source fingerprint changed; review the arithmetic sites")
    sites = [
        ("x = (et - Word(record)) / radius;",
         "x = CandidateB ? NormalizedTime(et, Word(record), radius) : (et - Word(record)) / radius;"),
        ("        double value = Word(start), derivative = 0;",
         "        if (CandidateB) return FixedBlockSum(start, count, x, differentiate);\n"
         "        double value = Word(start), derivative = 0;"),
    ]
    for original, replacement in sites:
        if source.count(original) != 1:
            parser.error(f"expected one arithmetic site: {original}")
        source = source.replace(original, replacement)
    released = CORE / "bin/Release/net10.0/SPICE.NET.Core.dll"
    if not released.is_file():
        parser.error("build SPICE.NET.Core in Release first")
    directory.mkdir(parents=True, exist_ok=False)
    generated = directory / "SpkKernel.g.cs"
    generated.write_text(source, encoding="utf-8")
    compiled = [generated, CORE / "SpkDaf.cs", HERE / "Candidate.cs", HERE / "Program.cs", HERE / "FormalOracle.cs",
                ROOT / "tests/SPICE.NET.Validation/OrbitalAgreement.cs"]
    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    props = ET.SubElement(project, "PropertyGroup")
    for key, value in dict(OutputType="Exe", TargetFramework="net10.0", ImplicitUsings="enable",
                           Nullable="enable", EnableDefaultCompileItems="false").items():
        ET.SubElement(props, key).text = value
    items = ET.SubElement(project, "ItemGroup")
    ref = ET.SubElement(items, "Reference", Include="SPICE.NET.Core")
    ET.SubElement(ref, "HintPath").text = str(released)
    ET.SubElement(ref, "Aliases").text = "released"
    for path in compiled:
        ET.SubElement(items, "Compile", Include=str(path))
    ET.indent(project)
    ET.ElementTree(project).write(directory / "SpkCandidate.csproj", encoding="utf-8")
    hashes = {p.name: digest(p) for p in [released, *compiled]}
    hashes["canonicalMeridianSource"] = EXPECTED
    (directory / "sources.json").write_text(json.dumps(hashes, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
