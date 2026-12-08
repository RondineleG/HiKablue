"""Check that a CycloneDX source inventory contains each locked dependency."""

import json
import subprocess
import sys
import tomllib
from pathlib import Path
from urllib.parse import unquote


def package_key(kind, name, version):
    return kind, name.casefold() if kind == "nuget" else name, version


def package_url(value):
    if not value.startswith("pkg:"):
        return None
    coordinate = value[4:].split("#", 1)[0].split("?", 1)[0]
    kind, _, package = coordinate.partition("/")
    name, separator, version = package.rpartition("@")
    if not separator or not name or not version:
        return None
    return package_key(kind, unquote(name), unquote(version))


def locked_packages(source):
    with (source / "engine-rust/Cargo.lock").open("rb") as manifest:
        yield from (
            package_key("cargo", package["name"], package["version"])
            for package in tomllib.load(manifest)["package"]
        )

    go = subprocess.check_output(
        ["go", "mod", "edit", "-json", str(source / "agent-go/go.mod")], cwd=source / "agent-go"
    )
    yield from (
        package_key("golang", package["Path"], package["Version"])
        for package in json.loads(go)["Require"]
    )

    for project in ("VpnControl", "VpnControl.Tests"):
        lock = source / "control-dotnet" / project / "packages.lock.json"
        for graph in json.loads(lock.read_bytes())["dependencies"].values():
            yield from (
                package_key("nuget", name, node["resolved"])
                for name, node in graph.items()
                if node["type"] != "Project"
            )

    dashboard_lock = source / "tests/dashboard/package-lock.json"
    for location, node in json.loads(dashboard_lock.read_bytes())["packages"].items():
        if location:
            name = node.get("name") or location.rsplit("node_modules/", 1)[-1]
            yield package_key("npm", name, node["version"])


def main(report, source):
    bom = json.loads(report.read_bytes())
    if bom.get("bomFormat") != "CycloneDX" or not str(bom.get("specVersion", "")).startswith("1."):
        sys.exit("Invalid CycloneDX inventory header")
    expected = set(locked_packages(source))
    inventory = {package_url(component.get("purl", "")) for component in bom["components"]}
    for kind in ("cargo", "golang", "nuget", "npm"):
        if not any(item[0] == kind for item in expected):
            sys.exit(f"No {kind} dependencies found in committed manifests")
    if missing := expected - inventory:
        formatted = ", ".join(f"{kind}/{name}@{version}" for kind, name, version in sorted(missing))
        sys.exit(f"Locked dependencies missing from SBOM: {formatted}")
    print(f"CycloneDX inventory covers all {len(expected)} locked package coordinates.")


if __name__ == "__main__":
    main(Path(sys.argv[1]), Path(sys.argv[2]).resolve())
