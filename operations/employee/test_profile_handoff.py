"""Keep the offline examples and the employee's two terminal commands in sync."""

from pathlib import Path
import re
import shlex
import tomllib
import unittest

import codex_profile


GUIDE = Path(__file__).resolve().parents[2] / "docs/operations/member-pilot.md"


class ProfileHandoffTests(unittest.TestCase):
    def test_work_profile_examples_select_the_generated_entry_for_both_steps(self):
        # Treat examples as data. Never execute commands from a Markdown file.
        guide = GUIDE.read_text(encoding="utf-8")
        section = guide.split("## Prepare a Codex CLI work profile offline\n", 1)[1].split("\n## ", 1)[0]
        examples = re.findall(r"^```sh\n(.*?)\n```$", section, re.M | re.S)
        prepare = "python3 -IB operations/employee/codex_profile.py "
        inputs = [shlex.split(example.removeprefix(prepare).replace("\\\n", ""))
                  for example in examples if example.startswith((prepare + "callback", prepare + "profile"))]
        self.assertEqual([args[0] for args in inputs], ["callback", "profile"])
        callback, profile = inputs
        expected = codex_profile.render(callback)
        self.assertEqual(profile[profile.index("--registered-callback") + 1], expected)
        settings = tomllib.loads(codex_profile.render(profile))
        entry, = settings["mcp_servers"]

        # Preserve shell quoting. Single quotes would pass a literal $HOME.
        steps = [example for example in examples if "codex mcp" in example]
        prefix = 'env CODEX_HOME="$HOME/Work Codex" codex mcp'
        self.assertEqual(steps, [f"{prefix} get {entry}", f"{prefix} login {entry}"])
