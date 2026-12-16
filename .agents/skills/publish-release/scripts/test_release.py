import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import release


class PublicationTests(unittest.TestCase):
    def setUp(self):
        self.plan = {
            "repository": "example/integration",
            "tag": "release-2026-01-01",
            "commit": "a" * 40,
            "versions": {"17": "17.2.0", "18": "18.5.0", "19": "19.1.0"},
        }
        self.packages = release.package_entries(self.plan)
        folder = Path(self.enterContext(tempfile.TemporaryDirectory()))
        for item in self.packages:
            (folder / item["file"]).write_bytes(b"test")
        self.enterContext(patch.object(release, "OUTPUT", folder))
        self.enterContext(patch.dict(os.environ, NUGET_TOKEN="test"))
        self.enterContext(patch.object(release, "check", return_value={"packages": self.packages}))
        self.enterContext(patch.object(release, "stage", return_value={"draft": True}))
        self.run_command = self.enterContext(patch.object(release, "run"))
        self.status = self.enterContext(patch.object(release, "nuget_status"))
        self.clock = self.enterContext(patch.object(release, "time"))
        self.clock.monotonic.return_value = 0
        self.clock.sleep.side_effect = self.advance

    def advance(self, seconds):
        self.clock.monotonic.return_value += seconds

    def test_slow_indexing_shares_one_wait_across_all_uploads(self):
        def status(content, item, commit):
            return "new" if self.clock.monotonic() < 600 else "verified"

        self.status.side_effect = status
        release.publish(self.plan)

        self.assertEqual(self.clock.monotonic(), 600)
        self.assertEqual([call.args[0] for call in self.run_command.call_args_list], ["dotnet"] * 9 + ["gh"])

    def test_timeout_keeps_draft_and_names_only_the_missing_package(self):
        self.status.side_effect = lambda content, item, commit: "new" if item == self.packages[-1] else "verified"
        with self.assertRaises(RuntimeError) as error:
            release.publish(self.plan)

        self.assertEqual(self.clock.monotonic(), 1200)
        self.assertIn(self.packages[-1]["file"], str(error.exception))
        self.assertNotIn(self.packages[0]["file"], str(error.exception))
        self.run_command.assert_called_once()
        self.assertEqual(self.run_command.call_args.args[0], "dotnet")

    def test_lost_response_must_be_verified_before_continuing(self):
        self.run_command.side_effect = [RuntimeError("response lost"), None]
        self.status.side_effect = ["new", "new"] + ["verified"] * 9
        release.publish(self.plan)

        self.assertEqual([call.args[0] for call in self.run_command.call_args_list], ["dotnet", "gh"])
        self.assertEqual(self.status.call_args_list[2].args[1], self.packages[0])

    def test_conflicting_package_stops_publication(self):
        self.status.side_effect = ["new"] * 9 + [ValueError("conflicting payload")]
        with self.assertRaisesRegex(ValueError, "conflicting payload"):
            release.publish(self.plan)

        self.assertTrue(all(call.args[0] == "dotnet" for call in self.run_command.call_args_list))

    def test_unconfirmed_push_error_stops_before_the_next_upload(self):
        self.run_command.side_effect = RuntimeError("response lost")
        self.status.return_value = "new"
        with self.assertRaises(RuntimeError) as error:
            release.publish(self.plan)

        self.run_command.assert_called_once()
        self.assertEqual(str(error.exception.__context__), "response lost")
