"""Require all dependency inventories and enforce the advisory threshold."""

import json
import re
import sys
from datetime import date, datetime, timezone
from pathlib import Path

REQUIRED = {
    "engine-rust/Cargo.lock": "cargo",
    "agent-go/go.mod": "gomod",
    "tests/dashboard/package-lock.json": "npm",
    "control-dotnet/VpnControl/packages.lock.json": "nuget",
    "control-dotnet/VpnControl.Tests/packages.lock.json": "nuget",
}
EXCEPTION_FIELDS = {"target", "id", "package", "version", "owner", "reason", "issue", "approved", "expires"}
BLOCKING = {"UNKNOWN", "HIGH", "CRITICAL"}


def nonempty(value):
    return isinstance(value, str) and bool(value.strip())


def results(report):
    if report["SchemaVersion"] != 2 or report["ArtifactType"] != "filesystem":
        raise ValueError("Unsupported scanner report")
    entries = report["Results"]
    if entries is None:
        return []
    if not isinstance(entries, list):
        raise ValueError("Malformed scanner result list")
    return entries


def check_secrets(report):
    for result in results(report):
        if not nonempty(result["Target"]) or not nonempty(result["Class"]):
            raise ValueError("Malformed secret scan result")
        if result["Class"] != "secret" and "Secrets" not in result:
            continue
        findings = result["Secrets"]
        if not isinstance(findings, list) or not findings:
            raise ValueError("Malformed secret findings")
        return 1
    return 0


def evaluate(report, exceptions, today):
    if not isinstance(exceptions, list):
        raise ValueError("Malformed advisory exception list")
    active = set()
    for entry in exceptions:
        if set(entry) != EXCEPTION_FIELDS or not all(nonempty(value) for value in entry.values()):
            raise ValueError("Malformed advisory exception")
        key = (entry["target"], entry["id"], entry["package"], entry["version"])
        approved = date.fromisoformat(entry["approved"])
        expires = date.fromisoformat(entry["expires"])
        if (
            entry["target"] not in REQUIRED
            or not re.fullmatch(r"@[A-Za-z0-9][A-Za-z0-9/-]*", entry["owner"])
            or not re.fullmatch(r"#[1-9][0-9]*", entry["issue"])
            or not approved <= today < expires
            or not 0 < (expires - approved).days <= 30
            or key in active
        ):
            raise ValueError("Invalid, duplicate, or expired advisory exception")
        active.add(key)

    inventories = set()
    blocked = False
    for result in results(report):
        target = result["Target"]
        if target not in REQUIRED:
            continue
        packages = result.get("Packages")
        if (
            target in inventories
            or result["Class"] != "lang-pkgs"
            or result["Type"] != REQUIRED[target]
            or not isinstance(packages, list)
            or not all(nonempty(package["Name"]) for package in packages)
            or not any(nonempty(package.get("Version")) for package in packages)
        ):
            raise ValueError(f"Malformed dependency inventory for {target}")
        inventories.add(target)
        findings = result.get("Vulnerabilities")
        if findings is not None and not isinstance(findings, list):
            raise ValueError(f"Malformed vulnerability list for {target}")
        for finding in findings or []:
            identifier, package, version = (
                finding["VulnerabilityID"], finding["PkgName"], finding["InstalledVersion"]
            )
            if not all(nonempty(value) for value in (identifier, package, version)):
                raise ValueError(f"Malformed advisory in {target}")
            severity = finding.get("Severity", "UNKNOWN")
            if severity not in {"LOW", "MEDIUM", "HIGH", "CRITICAL", "UNKNOWN"}:
                severity = "UNKNOWN"
            key = (target, identifier, package, version)
            if severity in BLOCKING:
                blocked |= key not in active
            state = " (temporary exception)" if key in active else ""
            fixed = finding.get("FixedVersion") or "unavailable"
            print(f"{severity} {identifier} {target} {package}@{version} fixed={fixed}{state}")

    if missing := REQUIRED.keys() - inventories:
        raise ValueError("Dependency inventory missing for " + ", ".join(sorted(missing)))
    return int(blocked)


if __name__ == "__main__":
    try:
        report = json.loads(Path(sys.argv[2]).read_text())
        if sys.argv[1] == "secrets":
            sys.exit(check_secrets(report))
        sys.exit(evaluate(
            report,
            json.loads(Path(sys.argv[3]).read_text()),
            datetime.now(timezone.utc).date(),
        ))
    except (KeyError, OSError, TypeError, ValueError, AttributeError, IndexError):
        sys.exit("Scanner policy could not be evaluated because an input was missing or malformed.")
