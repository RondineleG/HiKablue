import unittest
from datetime import date

from policy import REQUIRED, check_secrets, evaluate


class ScanPolicyTests(unittest.TestCase):
    def setUp(self):
        self.today = date(2026, 1, 1)
        self.report = {"SchemaVersion": 2, "ArtifactType": "filesystem", "Results": [
            {"Target": target, "Class": "lang-pkgs", "Type": kind,
             "Packages": [{"Name": "fixture", "Version": "1"}]}
            for target, kind in REQUIRED.items()
        ]}
        self.result = self.report["Results"][0]
        self.finding = {
            "VulnerabilityID": "TEST-ADVISORY",
            "PkgName": "fixture",
            "InstalledVersion": "1",
            "FixedVersion": "2",
            "Severity": "HIGH",
        }
        self.exception = {
            "target": self.result["Target"], "id": "TEST-ADVISORY", "package": "fixture",
            "version": "1", "owner": "@maintainer", "reason": "fixture", "issue": "#38",
            "approved": "2026-01-01", "expires": "2026-01-15",
        }

    def test_clean_complete_inventory_passes(self):
        self.assertEqual(evaluate(self.report, [], self.today), 0)

    def test_missing_inventory_fails_closed(self):
        self.report["Results"].pop()
        with self.assertRaisesRegex(ValueError, "inventory missing"):
            evaluate(self.report, [], self.today)

    def test_dashboard_dev_dependency_is_required_and_enforced(self):
        target = "tests/dashboard/package-lock.json"
        self.assertEqual(REQUIRED[target], "npm")
        results = self.report["Results"]
        dashboard = next(item for item in results if item["Target"] == target)
        dashboard["Vulnerabilities"] = [self.finding]
        self.assertEqual(evaluate(self.report, [], self.today), 1)
        results.remove(dashboard)
        with self.assertRaisesRegex(ValueError, "inventory missing"):
            evaluate(self.report, [], self.today)

    def test_blocking_advisory_and_expiring_exception(self):
        self.result["Vulnerabilities"] = [self.finding]
        self.assertEqual(evaluate(self.report, [], self.today), 1)
        self.assertEqual(evaluate(self.report, [self.exception], self.today), 0)
        self.exception["version"] = "0"
        self.assertEqual(evaluate(self.report, [self.exception], self.today), 1)
        self.exception["expires"] = self.today.isoformat()
        with self.assertRaisesRegex(ValueError, "expired"):
            evaluate(self.report, [self.exception], self.today)

    def test_blocking_severity_threshold(self):
        for severity in ("LOW", "MEDIUM", "HIGH", "CRITICAL", "UNKNOWN", None):
            with self.subTest(severity=severity):
                self.result["Vulnerabilities"] = [{**self.finding, "Severity": severity}]
                self.assertEqual(evaluate(self.report, [], self.today), int(severity not in {"LOW", "MEDIUM"}))

    def test_inventory_shape_and_duplicate_targets(self):
        original = self.result["Packages"]
        for packages in ([], "fixture", [{"Name": "fixture"}]):
            with self.subTest(packages=packages), self.assertRaisesRegex(ValueError, "inventory"):
                self.result["Packages"] = packages
                evaluate(self.report, [], self.today)
        self.result["Packages"] = original
        self.report["Results"].append(self.result)
        with self.assertRaisesRegex(ValueError, "inventory"):
            evaluate(self.report, [], self.today)

    def test_malformed_finding_list_fails_closed(self):
        self.result["Vulnerabilities"] = {}
        with self.assertRaisesRegex(ValueError, "vulnerability list"):
            evaluate(self.report, [], self.today)

    def test_exception_requires_accountable_approval(self):
        for key, value in (("owner", "unassigned"), ("issue", ""), ("approved", "2026-01-02"),
                           ("expires", "2026-02-01")):
            with self.subTest(key=key), self.assertRaises(ValueError):
                evaluate(self.report, [{**self.exception, key: value}], self.today)
        with self.assertRaisesRegex(ValueError, "duplicate"):
            evaluate(self.report, [self.exception, self.exception], self.today)

    def test_secret_report_with_findings_blocks(self):
        self.report["Results"] = [{"Target": "fixture", "Class": "secret", "Secrets": [{}]}]
        self.assertEqual(check_secrets(self.report), 1)

    def test_secret_report_must_exist_and_be_well_formed(self):
        self.assertEqual(check_secrets(self.report), 0)  # Package metadata may also be present.
        self.report["Results"] = None
        self.assertEqual(check_secrets(self.report), 0)
        self.report["Results"] = [{"Target": "fixture", "Class": "secret", "Secrets": {}}]
        with self.assertRaises(ValueError):
            check_secrets(self.report)
        with self.assertRaises(KeyError):
            check_secrets({})

    def test_outage_report_is_not_clean(self):
        with self.assertRaises(KeyError):
            evaluate({}, [], self.today)


if __name__ == "__main__":
    unittest.main()
