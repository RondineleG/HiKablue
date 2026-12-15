import json
from pathlib import Path
import unittest

from main_rule import enforced


class MainRuleTests(unittest.TestCase):
    def setUp(self):
        path = Path(__file__).resolve().parents[2] / "docs/main-security.ruleset.json"
        self.policy = json.loads(path.read_text())

    def test_import_is_active_only_on_main(self):
        self.assertEqual(self.policy["conditions"]["ref_name"],
                         {"include": ["refs/heads/main"], "exclude": []})
        self.assertEqual(self.policy["enforcement"], "active")
        self.assertEqual(self.policy["bypass_actors"], [])
        self.assertTrue(enforced(self.policy["rules"]))

    def test_wrong_app_and_missing_rules_do_not_authorize_signing(self):
        for rules in (None, {}, [], [None], [{"type": "pull_request"}]):
            self.assertFalse(enforced(rules))
        rules = self.policy["rules"]
        check = rules[0]["parameters"]["required_status_checks"][0]
        check["context"] = "optional check"
        self.assertFalse(enforced(rules))
        check["context"] = "Dependency and secret scan"
        for app in (None, 0, 15369):
            check["integration_id"] = app
            self.assertFalse(enforced(rules))
