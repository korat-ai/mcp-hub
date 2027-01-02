"""Exercise the current CLI scenarios without starting services or the CLI."""

from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, call, patch

import check_versions as check


class CurrentChecksTests(unittest.TestCase):
    def test_main_dispatches_fresh_stages_from_one_checkout(self):
        directory = Path("/tmp/current-test")
        database = object()
        report = check.Report()
        checkout = Path(".").resolve()

        def run(checks):
            checks(database, directory, report)
            return 0

        with patch.object(check.sys, "argv", ["check_versions.py", "."]), \
                patch.object(check, "run", side_effect=run), \
                patch.object(check, "Stage") as stage, \
                patch.object(check, "publication") as publication, \
                patch.object(check, "renewal") as renewal, \
                patch.object(check, "expiration") as expiration:
            self.assertEqual(check.main(), 0)
        self.assertEqual(stage.call_args_list, [
            call(checkout, database, directory / name)
            for name in ("publication", "renewal", "expiration")
        ])
        for scenario in (publication, renewal, expiration):
            scenario.assert_called_once_with(stage.return_value.__enter__.return_value, checkout, report)
        self.assertEqual(stage.return_value.__exit__.call_count, 3)

    def test_main_requires_one_checkout(self):
        with patch.object(check.sys, "argv", ["check_versions.py", ".", "."]), \
                patch.object(check, "run") as run, patch("builtins.print"):
            self.assertEqual(check.main(), 2)
        run.assert_not_called()

    def test_publication_exercises_both_tool_paths_and_app_renewal(self):
        stage = MagicMock()
        publisher, app, encrypted = MagicMock(), MagicMock(), MagicMock()
        app.call_encrypted.return_value = check.THE_NOTE

        def call_encrypted(server):
            self.assertEqual(server, "diary")
            if app.app_token == "expired":
                app.app_token = "renewed"
            return check.THE_NOTE

        app.call_encrypted.side_effect = call_encrypted
        report = check.Report()
        checkout = Path(".")
        with patch.object(check, "Computer", side_effect=[publisher, app, encrypted]) as computers, \
                patch.object(check, "set_up_encryption", return_value=(0, "")) as setup, \
                patch.object(check, "use_without_encryption", return_value=check.THE_NOTE) as unencrypted, \
                patch("builtins.print"):
            check.publication(stage, checkout, report)
        self.assertEqual(report.failed, 0)
        self.assertEqual(computers.call_args_list, [
            call(name, checkout, stage) for name in ("publisher", "app", "encrypted-publisher")
        ])
        publisher.add.assert_called_once_with("notes")
        publisher.publish.assert_called_once_with("notes")
        unencrypted.assert_called_once_with(stage.owner, "notes")
        encrypted.add.assert_called_once_with("diary", "--encrypted-only")
        encrypted.publish.assert_called_once_with("diary")
        setup.assert_called_once_with(stage, app, "diary")
        self.assertEqual(app.call_encrypted.call_args_list, [call("diary"), call("diary")])
        self.assertEqual(app.app_token, "renewed")

    def test_renewal_requires_a_working_stream_past_the_original_expiry(self):
        for delivered, connections, failed in ((True, 1, 0), (False, 1, 1), (True, 2, 1)):
            with self.subTest(delivered=delivered, connections=connections):
                stage = SimpleNamespace(provider=SimpleNamespace(renewals=0), owner=object())
                clock = SimpleNamespace(now=0.0)
                publisher = MagicMock()
                publisher.publish.return_value.text = " online -> " * connections
                issued = []

                def sign_in():
                    issued.append((stage.provider.cli_token_seconds, stage.provider.cli_token_expires))

                def tick(seconds):
                    clock.now += seconds
                    if clock.now >= 30 and not stage.provider.renewals:
                        stage.provider.renewals += 1

                def read(owner, server):
                    if not delivered and clock.now >= issued[0][1] + 30:
                        raise check.Failure("The Hub did not receive the renewal")
                    return check.THE_NOTE

                publisher.sign_in.side_effect = sign_in
                report = check.Report()
                with patch.object(check, "Computer", return_value=publisher), \
                        patch.object(check.time, "monotonic", side_effect=lambda: clock.now), \
                        patch.object(check.time, "sleep", side_effect=tick), \
                        patch.object(check, "use_without_encryption", side_effect=read) as use, \
                        patch("builtins.print"):
                    check.renewal(stage, Path("."), report)
                self.assertEqual(issued, [(30, 30)])
                self.assertGreater(clock.now, 60)
                self.assertEqual(stage.provider.renewals, 1)
                self.assertEqual(stage.provider.cli_token_expires, 3600)
                use.assert_called_once_with(stage.owner, "recipes")
                self.assertEqual(report.failed, failed)

    def test_expiration_requires_tool_response_after_recovery(self):
        stage = SimpleNamespace(provider=SimpleNamespace(is_down=False), owner=object())
        publisher = MagicMock()
        program = publisher.publish.return_value

        def wait_for(what, attempt, *_):
            if what == "the hub to end the connection":
                self.assertTrue(stage.provider.is_down)
                program.text = " online -> Disconnected"
            elif what == "another attempt":
                self.assertTrue(stage.provider.is_down)
                program.text += "The gateway refused this runtime"
            else:
                self.assertEqual(what, "a new connection")
                self.assertFalse(stage.provider.is_down)
                self.assertEqual(stage.provider.cli_token_expires, 3600)
                program.text += " online -> "
            self.assertTrue(attempt())

        for answer, failed in ((check.THE_NOTE, 0), (None, 1)):
            with self.subTest(answer=answer):
                report = check.Report()
                stage.provider.is_down = False
                with patch.object(check, "Computer", return_value=publisher), \
                        patch.object(check, "wait_for", side_effect=wait_for), \
                        patch.object(check, "use_without_encryption", return_value=answer) as use, \
                        patch("builtins.print"):
                    check.expiration(stage, Path("."), report)
                use.assert_called_once_with(stage.owner, "letters")
                self.assertEqual(report.failed, failed)


if __name__ == "__main__":
    unittest.main()
