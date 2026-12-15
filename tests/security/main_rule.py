"""Verify the effective GitHub ruleset check before signing a candidate."""
import json
import subprocess
import sys


def enforced(rules):
    if not isinstance(rules, list):
        return False
    for rule in rules:
        if not isinstance(rule, dict) or rule.get("type") != "required_status_checks":
            continue
        parameters = rule.get("parameters")
        if not isinstance(parameters, dict):
            continue
        checks = parameters.get("required_status_checks")
        if not isinstance(checks, list):
            continue
        for check in checks:
            if (isinstance(check, dict)
                    and check.get("context") == "Dependency and secret scan"
                    and check.get("integration_id") == 15368):
                return True
    return False


if __name__ == "__main__":
    try:
        data = subprocess.check_output([
            "gh", "api", "repos/RondineleG/HiKablue/rules/branches/main",
        ])
        if not enforced(json.loads(data)):
            sys.exit("Missing required GitHub Actions security check on main. See docs/ci-runbook.md.")
    except (OSError, subprocess.CalledProcessError, ValueError):
        sys.exit("Cannot verify effective rules on main. Signing is blocked.")
    print("The GitHub Actions security scan is required on main.")
