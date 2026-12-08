"""Require all dependency inventories and enforce the advisory threshold."""

import json
import sys
from datetime import date
from pathlib import Path

REQUIRED = {
    "engine-rust/Cargo.lock",
    "agent-go/go.mod",
    "control-dotnet/VpnControl/packages.lock.json",
    "control-dotnet/VpnControl.Tests/packages.lock.json",
}
BLOCKING = {"UNKNOWN", "HIGH", "CRITICAL"}


def evaluate(report, exceptions, today):
    active = {}
    for entry in exceptions:
        key = (entry["target"], entry["id"], entry["package"], entry["version"])
        expires = date.fromisoformat(entry["expires"])
        if (
            entry["target"] not in REQUIRED
            or not all(isinstance(value, str) and value.strip() for value in key)
            or not entry["owner"].strip()
            or not entry["reason"].strip()
            or not 0 < (expires - today).days <= 30
            or key in active
        ):
            raise ValueError("Invalid, duplicate, or expired advisory exception")
        active[key] = entry

    inventories = set()
    blocked = False
    for result in report["Results"]:
        target = result["Target"]
        if target not in REQUIRED:
            continue
        if result.get("Packages"):
            inventories.add(target)
        for finding in result.get("Vulnerabilities") or []:
            identifier, package, version = (
                finding["VulnerabilityID"], finding["PkgName"], finding["InstalledVersion"]
            )
            severity = finding.get("Severity", "UNKNOWN")
            if severity not in {"LOW", "MEDIUM", "HIGH", "CRITICAL", "UNKNOWN"}:
                severity = "UNKNOWN"
            key = (target, identifier, package, version)
            if severity in BLOCKING:
                blocked |= key not in active
            state = " (temporary exception)" if key in active else ""
            fixed = finding.get("FixedVersion") or "unavailable"
            print(f"{severity} {identifier} {target} {package}@{version} fixed={fixed}{state}")

    if missing := REQUIRED - inventories:
        raise ValueError("Dependency inventory missing for " + ", ".join(sorted(missing)))
    return int(blocked)


if __name__ == "__main__":
    try:
        sys.exit(evaluate(
            json.loads(Path(sys.argv[1]).read_text()),
            json.loads(Path(sys.argv[2]).read_text()),
            date.today(),
        ))
    except (KeyError, OSError, TypeError, ValueError, AttributeError) as error:
        sys.exit(f"Dependency policy could not be evaluated: {error}")
