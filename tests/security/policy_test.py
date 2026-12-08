import unittest
from datetime import date

from policy import REQUIRED, evaluate


class ScanPolicyTests(unittest.TestCase):
    def setUp(self):
        self.today = date(2026, 1, 1)
        self.report = {"Results": [
            {"Target": target, "Packages": [{"Name": "fixture"}]} for target in sorted(REQUIRED)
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
            "version": "1", "owner": "maintainer", "reason": "fixture", "expires": "2026-01-15",
        }

    def test_clean_complete_inventory_passes(self):
        self.assertEqual(evaluate(self.report, [], self.today), 0)

    def test_missing_inventory_fails_closed(self):
        self.report["Results"].pop()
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

    def test_outage_report_is_not_clean(self):
        with self.assertRaises(KeyError):
            evaluate({}, [], self.today)


if __name__ == "__main__":
    unittest.main()
