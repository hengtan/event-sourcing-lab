import base64
import contextlib
import importlib.util
import io
import pathlib
import re
import tempfile
import os
import unittest
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("onboarding", ROOT / "scripts" / "onboarding.py")
onboarding = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(onboarding)


class Bootstrap(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.env = pathlib.Path(self.folder.name) / ".env"
        self.template = ROOT / ".env.example"

    def value(self, name):
        return onboarding.read_value(self.env.read_text(encoding="utf-8"), name)

    def test_a_fresh_clone_gets_every_secret_the_compose_file_requires(self):
        onboarding.bootstrap(self.env, self.template)

        for name in onboarding.SECRETS:
            self.assertIsNone(onboarding.secret_problem(name, self.value(name)), name)
        self.assertEqual(self.env.stat().st_mode & 0o777, 0o600)

    def test_running_it_twice_leaves_the_file_byte_for_byte_the_same(self):
        onboarding.bootstrap(self.env, self.template)
        first = self.env.read_bytes()

        report = onboarding.bootstrap(self.env, self.template)

        self.assertEqual(self.env.read_bytes(), first)
        self.assertEqual(report[0], "unchanged .env")

    def test_a_secret_the_developer_already_set_is_never_replaced(self):
        mine = base64.b64encode(b"k" * 32).decode()
        text = self.template.read_text(encoding="utf-8").replace("PRIVACY_MASTER_KEY=\n", f"PRIVACY_MASTER_KEY={mine}\n")
        self.env.write_text(text, encoding="utf-8")

        onboarding.bootstrap(self.env, self.template)

        self.assertEqual(self.value("PRIVACY_MASTER_KEY"), mine)
        self.assertTrue(self.value("BFF_SESSION_KEY"))

    def test_an_older_env_without_a_newer_secret_line_gets_it_appended(self):
        text = re.sub(r"^BFF_SESSION_KEY=.*\n", "", self.template.read_text(encoding="utf-8"), flags=re.MULTILINE)
        self.env.write_text(text.rstrip("\n"), encoding="utf-8")

        onboarding.bootstrap(self.env, self.template)

        self.assertIsNone(onboarding.secret_problem("BFF_SESSION_KEY", self.value("BFF_SESSION_KEY")))
        self.assertEqual(self.env.read_text(encoding="utf-8").count("\nBFF_SESSION_KEY="), 1)

    def test_a_new_env_is_created_private_instead_of_tightened_after_the_secrets_are_written(self):
        previous = os.umask(0o022)
        self.addCleanup(os.umask, previous)

        with mock.patch.object(onboarding.os, "chmod"):
            onboarding.bootstrap(self.env, self.template)

        self.assertEqual(self.env.stat().st_mode & 0o777, 0o600)

    def test_an_older_env_with_a_looser_mode_never_holds_the_new_secret_under_that_mode(self):
        text = re.sub(r"^BFF_SESSION_KEY=.*\n", "", self.template.read_text(encoding="utf-8"), flags=re.MULTILINE)
        self.env.write_text(text, encoding="utf-8")
        self.env.chmod(0o644)

        with mock.patch.object(onboarding.os, "chmod"):
            onboarding.bootstrap(self.env, self.template)

        self.assertEqual(self.env.stat().st_mode & 0o777, 0o600)
        self.assertTrue(self.value("BFF_SESSION_KEY"))
        self.assertEqual([p.name for p in self.env.parent.iterdir()], [".env"])

    def test_inline_comments_are_read_the_way_compose_reads_them(self):
        cases = {
            "KEY=abc # note\n": "abc",
            "KEY=abc  #note\n": "abc",
            "KEY=abc#def\n": "abc#def",
            "KEY=abc\t# note\n": "abc\t# note",
            "KEY= # note\n": "# note",
            "KEY=#x\n": "#x",
            "KEY=  abc   \n": "abc",
            'KEY="abc" # note\n': "abc",
            "KEY='abc' # n\n": "abc",
            'KEY="a # b"\n': "a # b",
        }
        for text, expected in cases.items():
            self.assertEqual(onboarding.read_value(text, "KEY"), expected, text)

    def test_a_secret_followed_by_an_inline_comment_is_kept_and_passes(self):
        mine = base64.b64encode(b"k" * 32).decode()
        text = self.template.read_text(encoding="utf-8").replace("PRIVACY_MASTER_KEY=\n", f"PRIVACY_MASTER_KEY={mine} # mine\n")
        self.env.write_text(text, encoding="utf-8")

        onboarding.bootstrap(self.env, self.template)

        self.assertEqual(self.value("PRIVACY_MASTER_KEY"), mine)
        self.assertIsNone(onboarding.secret_problem("PRIVACY_MASTER_KEY", self.value("PRIVACY_MASTER_KEY")))
        self.assertIn(f"PRIVACY_MASTER_KEY={mine} # mine\n", self.env.read_text(encoding="utf-8"))

    def test_quoted_and_exported_secrets_are_read_as_compose_reads_them_and_kept(self):
        values = {name: base64.b64encode(bytes([65 + i]) * 48).decode() for i, name in enumerate(onboarding.SECRETS)}
        values["PRIVACY_MASTER_KEY"] = base64.b64encode(b"p" * 32).decode()
        text = (f'PRIVACY_MASTER_KEY="{values["PRIVACY_MASTER_KEY"]}"\n'
                f'export AUTH_SIGNING_KEY={values["AUTH_SIGNING_KEY"]}\n'
                f"BFF_SESSION_KEY='{values['BFF_SESSION_KEY']}'\n"
                f'PASSWORD_PEPPER=\nPASSWORD_PEPPER={values["PASSWORD_PEPPER"]}\n')
        self.env.write_text(text, encoding="utf-8")

        report = onboarding.bootstrap(self.env, self.template)

        self.assertEqual(report[0], "unchanged .env")
        self.assertEqual(self.env.read_text(encoding="utf-8"), text)
        for name, value in values.items():
            self.assertEqual(self.value(name), value, name)
            self.assertIsNone(onboarding.secret_problem(name, self.value(name)), name)

    def test_an_empty_last_line_is_the_one_filled_because_compose_reads_the_last(self):
        kept = base64.b64encode(b"q" * 32).decode()
        text = self.template.read_text(encoding="utf-8") + f"export PASSWORD_PEPPER={kept}\nexport PASSWORD_PEPPER=\n"
        self.env.write_text(text, encoding="utf-8")

        onboarding.bootstrap(self.env, self.template)

        self.assertIsNone(onboarding.secret_problem("PASSWORD_PEPPER", self.value("PASSWORD_PEPPER")))
        self.assertNotEqual(self.value("PASSWORD_PEPPER"), kept)
        self.assertIn(f"export PASSWORD_PEPPER={kept}\nexport PASSWORD_PEPPER=", self.env.read_text(encoding="utf-8"))

    def test_the_report_never_carries_a_secret(self):
        report = onboarding.bootstrap(self.env, self.template, generate=lambda size: "S" * 64)

        self.assertNotIn("S" * 64, "\n".join(report))


class Doctor(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.env = pathlib.Path(self.folder.name) / ".env"

    def doctor(self):
        with contextlib.redirect_stdout(io.StringIO()) as out:
            code = onboarding.doctor(self.env, include_tools=False)
        return code, out.getvalue()

    def test_a_bootstrapped_env_passes(self):
        onboarding.bootstrap(self.env, ROOT / ".env.example")

        self.assertEqual(self.doctor()[0], 0)

    def test_a_missing_env_fails(self):
        code, out = self.doctor()

        self.assertEqual(code, 1)
        self.assertIn("make bootstrap", out)

    def test_an_empty_secret_fails_and_is_named(self):
        self.env.write_text((ROOT / ".env.example").read_text(encoding="utf-8"), encoding="utf-8")

        code, out = self.doctor()

        self.assertEqual(code, 1)
        self.assertIn("BFF_SESSION_KEY: is empty", out)

    def test_a_short_last_line_fails_even_when_an_earlier_line_is_valid(self):
        onboarding.bootstrap(self.env, ROOT / ".env.example")
        self.env.write_text(self.env.read_text(encoding="utf-8") + "PASSWORD_PEPPER=c2hvcnQ=\n", encoding="utf-8")

        code, out = self.doctor()

        self.assertEqual(code, 1)
        self.assertIn("PASSWORD_PEPPER: must decode to at least 32 bytes", out)

    def test_each_secret_is_held_to_the_rule_its_service_applies(self):
        self.assertIsNotNone(onboarding.secret_problem("PRIVACY_MASTER_KEY", base64.b64encode(b"k" * 48).decode()))
        self.assertIsNotNone(onboarding.secret_problem("PASSWORD_PEPPER", base64.b64encode(b"k" * 16).decode()))
        self.assertIsNotNone(onboarding.secret_problem("PASSWORD_PEPPER", "not base64 at all"))
        self.assertIsNotNone(onboarding.secret_problem("AUTH_SIGNING_KEY", "short"))
        self.assertIsNone(onboarding.secret_problem("AUTH_SIGNING_KEY", "x" * 32))


class Drift(unittest.TestCase):
    def test_bootstrap_knows_every_secret_the_compose_file_refuses_to_start_without(self):
        compose = (ROOT / "infra" / "docker-compose.yml").read_text(encoding="utf-8")
        required = set(re.findall(r"\$\{([A-Z0-9_]+):\?", compose))

        self.assertTrue(required)
        self.assertEqual(required - set(onboarding.SECRETS), set())

    def test_every_secret_has_an_empty_line_in_the_example_for_bootstrap_to_fill(self):
        example = (ROOT / ".env.example").read_text(encoding="utf-8")

        for name in onboarding.SECRETS:
            self.assertEqual(onboarding.read_value(example, name), "", name)


if __name__ == "__main__":
    unittest.main()
