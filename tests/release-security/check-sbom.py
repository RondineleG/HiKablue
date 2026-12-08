"""Validate the expected CycloneDX source dependency inventory."""

import json
import sys
from pathlib import Path

bom = json.loads(Path(sys.argv[1]).read_bytes())
if bom.get("bomFormat") != "CycloneDX" or not str(bom.get("specVersion", "")).startswith("1."):
    sys.exit("Invalid CycloneDX inventory header")
packages = {component.get("purl", "").lower() for component in bom["components"]}
for required in ("pkg:cargo/tokio@", "pkg:golang/google.golang.org/grpc@", "pkg:nuget/npgsql@"):
    if not any(package.startswith(required) for package in packages):
        sys.exit(f"Expected dependency missing from SBOM: {required.rstrip('@')}")
print(f"CycloneDX inventory contains {len(packages - {''})} package identifiers.")
