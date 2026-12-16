"""Tests for scripts/error-catalog.py, the generator and CI check of the error code catalog.

Each scenario writes a small fake src/ tree with the shapes the services use (Error factories, Results.Problem, Retryable, constants)
and runs the real scanner over it, so a code thrown but missing from the catalog, a dead code, an undeclared dynamic code and a code
without a domain must all fail, and the real repository must pass.
"""
import contextlib
import importlib.util
import io
import json
import pathlib
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts" / "error-catalog.py"

spec = importlib.util.spec_from_file_location("error_catalog", SCRIPT)
catalog = importlib.util.module_from_spec(spec)
sys.modules["error_catalog"] = catalog
spec.loader.exec_module(catalog)

ACCOUNT = """
namespace Lab.Accounts;

public static class AccountErrors
{
    public const string FrozenCode = "account.frozen";

    public static readonly Error Insufficient = Error.BusinessRule("account.insufficient_funds", "Not enough money.");
    public static readonly Error Frozen = Error.Forbidden(FrozenCode, "The account is frozen.");
    // public static readonly Error Gone = Error.NotFound("account.commented_out", "Never answered.");
}
"""

ENDPOINTS = """
namespace Lab.Accounts.Api;

public static class AccountEndpoints
{
    public static IResult Missing() =>
        Error.Failure(
            "bank.unavailable",
            "The bank did not answer.").ToProblem(StatusCodes.Status503ServiceUnavailable);

    public static IResult Behind() => Results.Problem(title: "projection.behind", detail: "Behind.", statusCode: StatusCodes.Status409Conflict);

    public static IResult Busy() => LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, AccountErrors.FrozenCode, "Busy.", 1);

    public static IResult Write(Error error) => Results.Problem(title: error.Code, detail: error.Message, statusCode: StatusCodes.Status400BadRequest);
}
"""


class FakeSource:
    def __init__(self, files):
        self.dir = tempfile.TemporaryDirectory()
        self.root = pathlib.Path(self.dir.name)
        for name, text in files.items():
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8")

    def scan(self, relays=None, legacy_titles=None, legacy_flat=None):
        return catalog.scan(self.root, relays or {}, legacy_titles or {}, legacy_flat or set())

    def close(self):
        self.dir.cleanup()


class ScanTests(unittest.TestCase):
    def setUp(self):
        self.source = FakeSource({
            "Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs": ACCOUNT,
            "Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs": ENDPOINTS,
        })
        self.addCleanup(self.source.close)
        self.relays = {("Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs", "error.Code"): (1, "relays an Error made elsewhere")}

    def write(self, name, text):
        path = self.source.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def test_every_shape_of_error_site_is_cataloged_with_its_status(self):
        result = self.source.scan(self.relays)

        self.assertEqual([], result.problems)
        statuses = {code: sorted(entry.statuses) for code, entry in result.entries.items()}
        self.assertEqual({
            "account.insufficient_funds": [422],
            "account.frozen": [403, 503],
            "bank.unavailable": [503],
            "projection.behind": [409],
        }, statuses)

    def test_a_commented_out_error_is_not_a_code(self):
        result = self.source.scan(self.relays)

        self.assertNotIn("account.commented_out", result.entries)

    def test_a_quote_inside_a_char_literal_does_not_hide_a_comment_or_a_code(self):
        self.write("Services/Accounts/Lab.Accounts.Api/StatementCsv.cs", """
public static class StatementCsv
{
    private static readonly char[] Q = [',', '"'];
    // public static readonly Error Retired = Error.NotFound("demo.retired", "old");
    public static readonly Error Escaped = Error.Validation(Pick('\\'', "demo.escaped"), "Escaped.");
    public static readonly Error Live = Error.Validation("demo.live", "Still answered.");
}
""")

        result = self.source.scan(self.relays)

        self.assertNotIn("demo.retired", result.entries)
        self.assertIn("demo.live", result.entries)
        self.assertEqual(1, len(result.problems), result.problems)
        self.assertIn("StatementCsv.cs:6: the code", result.problems[0])
        self.assertIn("demo.escaped", result.problems[0])

    def test_a_new_dynamic_code_in_a_file_that_already_relays_one_fails(self):
        self.write("Services/Accounts/Lab.Accounts.Api/AccountEndpoints.cs",
                   ENDPOINTS.replace("    public static IResult Write(",
                                     "    public static IResult Other(Error error) => Error.NotFound(error.Code, \"x\").ToProblem();\n\n    public static IResult Write("))

        failing = self.source.scan(self.relays)
        relays = {key: (2, reason) for key, (_, reason) in self.relays.items()}
        passing = self.source.scan(relays)

        self.assertTrue(any("RELAYS allows 1 use(s)" in p and "the sources have 2" in p for p in failing.problems), failing.problems)
        self.assertEqual([], passing.problems)

    def test_a_dynamic_code_that_is_not_declared_as_a_relay_fails(self):
        result = self.source.scan()

        self.assertEqual(1, len(result.problems))
        self.assertIn("'error.Code' is not a literal or a constant", result.problems[0])

    def test_a_relay_that_no_longer_exists_fails_so_the_list_cannot_rot(self):
        relays = dict(self.relays)
        relays[("Services/Accounts/Lab.Accounts.Api/Gone.cs", "code")] = (1, "removed")

        result = self.source.scan(relays)

        self.assertTrue(any("RELAYS lists" in p and "Gone.cs" in p for p in result.problems))

    def test_a_sentence_title_fails_unless_it_is_a_listed_legacy_title(self):
        self.write("Services/Orders/Lab.Orders.Host/OrdersService.cs",
                   'class OrdersService { IResult Bad() => Results.Problem(title: "Something went wrong", statusCode: StatusCodes.Status400BadRequest); }')

        failing = self.source.scan(self.relays)
        legacy = {("Services/Orders/Lab.Orders.Host/OrdersService.cs", "Something went wrong"): "older than the convention"}
        passing = self.source.scan(self.relays, legacy_titles=legacy)

        self.assertTrue(any("'Something went wrong' is not a stable code" in p for p in failing.problems))
        self.assertEqual([], passing.problems)

    def test_a_problem_without_a_title_fails(self):
        self.write("Services/Orders/Lab.Orders.Host/OrdersService.cs",
                   "class OrdersService { IResult Bad() => Results.Problem(detail: \"No title.\", statusCode: StatusCodes.Status400BadRequest); }")

        result = self.source.scan(self.relays)

        self.assertTrue(any("without a title" in p for p in result.problems))

    def test_a_new_code_without_a_domain_fails_and_a_frozen_one_passes(self):
        self.write("Services/Transfers/Lab.Transfers.Host/Gate.cs",
                   'class Gate { Error Full() => Error.Unavailable("queue_full", "Full."); }')

        failing = self.source.scan(self.relays)
        passing = self.source.scan(self.relays, legacy_flat={"queue_full"})

        self.assertTrue(any("queue_full has no domain" in p for p in failing.problems))
        self.assertEqual([], passing.problems)

    def test_a_constant_named_code_that_nothing_uses_is_not_cataloged(self):
        self.write("Services/Transfers/Lab.Transfers.Host/Unused.cs",
                   'class Unused { public const string UnusedCode = "transfer.never_answered"; }')

        result = self.source.scan(self.relays)

        self.assertNotIn("transfer.never_answered", result.entries)

    def test_a_method_that_maps_statuses_to_codes_is_resolved_with_each_status(self):
        self.write("BuildingBlocks/Lab.Web/FrameworkProblems.cs", """
public static class FrameworkProblems
{
    public const string NotFoundCode = "route.not_found";
    public static string CodeFor(int status) => status switch
    {
        StatusCodes.Status404NotFound => NotFoundCode,
        _ => $"http.{status}",
    };
    public static IResult For(int status) => Results.Problem(title: CodeFor(status), statusCode: status);
}
""")

        result = self.source.scan(self.relays)

        self.assertEqual([], result.problems)
        self.assertEqual([404], sorted(result.entries["route.not_found"].statuses))
        self.assertIn("http.{status}", result.entries)


class CheckTests(unittest.TestCase):
    """Runs main() in --check mode against a fake source and a fake set of committed outputs."""

    def setUp(self):
        self.source = FakeSource({"Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs": ACCOUNT})
        self.addCleanup(self.source.close)
        self.out = tempfile.TemporaryDirectory()
        self.addCleanup(self.out.cleanup)
        out = pathlib.Path(self.out.name)
        page = f"# Page\n\n{catalog.START}\n{catalog.END}\n"
        (out / "pt.md").write_text(page, encoding="utf-8")
        (out / "en.md").write_text(page, encoding="utf-8")
        self.patched = {
            "SRC": self.source.root,
            "RELAYS": {},
            "LEGACY_TITLES": {},
            "LEGACY_FLAT": set(),
            "CATALOG": out / "catalog.json",
            "TYPESCRIPT": out / "error-codes.ts",
            "DOCS": {"pt": out / "pt.md", "en": out / "en.md"},
            "ROOT": out,
        }
        self.saved = {name: getattr(catalog, name) for name in self.patched}
        for name, value in self.patched.items():
            setattr(catalog, name, value)
        self.addCleanup(lambda: [setattr(catalog, n, v) for n, v in self.saved.items()])

    def run_main(self, *argv):
        err = io.StringIO()
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(err):
            code = catalog.main(list(argv))
        return code, err.getvalue()

    def committed(self):
        return json.loads(self.patched["CATALOG"].read_text(encoding="utf-8"))

    def test_a_generated_catalog_passes_the_check(self):
        self.assertEqual(0, self.run_main()[0])

        self.assertEqual(0, self.run_main("--check")[0])
        self.assertEqual(["account.frozen", "account.insufficient_funds"], [c["code"] for c in self.committed()["codes"]])
        self.assertIn('"account.frozen",', self.patched["TYPESCRIPT"].read_text(encoding="utf-8"))
        self.assertIn("| `account.insufficient_funds` | 422 |", self.patched["DOCS"]["en"].read_text(encoding="utf-8"))

    def test_a_code_thrown_but_missing_from_the_catalog_fails(self):
        self.run_main()
        path = self.source.root / "Services/Accounts/Lab.Accounts.Domain/AccountErrors.cs"
        path.write_text(ACCOUNT.replace("// public", "public"), encoding="utf-8")

        code, err = self.run_main("--check")

        self.assertEqual(1, code)
        self.assertIn("account.commented_out is answered by the code but missing from the catalog", err)

    def test_a_dead_code_in_the_catalog_fails(self):
        self.run_main()
        data = self.committed()
        data["codes"].append({"code": "account.retired", "status": [410], "services": ["accounts"], "sources": []})
        self.patched["CATALOG"].write_text(json.dumps(data), encoding="utf-8")

        code, err = self.run_main("--check")

        self.assertEqual(1, code)
        self.assertIn("account.retired is in the catalog but no code answers it any more", err)

    def test_a_template_is_a_pattern_in_the_client_and_a_frozen_flat_code_is_flagged(self):
        path = self.source.root / "BuildingBlocks/Lab.Web/FrameworkProblems.cs"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("""
public static class FrameworkProblems
{
    public static string CodeFor(int status) => status switch
    {
        _ => $"http.{status}",
    };
    public static IResult For(int status) => Results.Problem(title: CodeFor(status), statusCode: status);
    public static IResult Busy() => Results.Problem(title: "rate_limited", statusCode: StatusCodes.Status429TooManyRequests);
}
""", encoding="utf-8")
        catalog.LEGACY_FLAT = {"rate_limited"}

        self.assertEqual(0, self.run_main()[0])

        client = self.patched["TYPESCRIPT"].read_text(encoding="utf-8")
        codes = {c["code"]: c for c in self.committed()["codes"]}
        literals = client.split("export const errorCodes = [", 1)[1].split("] as const;", 1)[0]
        self.assertIn('"rate_limited"', literals)
        self.assertNotIn("http.{status}", literals)
        self.assertIn("export const errorCodeTemplates = [\n  \"http.{status}\",\n] as const;", client)
        self.assertIn("| `http.${number}`;", client)
        self.assertIn("/^http\\.\\d{3}$/,", client)
        self.assertTrue(codes["http.{status}"]["template"])
        self.assertTrue(codes["rate_limited"]["legacy"])
        self.assertNotIn("legacy", codes["account.frozen"])
        self.assertNotIn("template", codes["account.frozen"])

    def test_a_stale_client_union_or_doc_table_fails(self):
        self.run_main()
        self.patched["TYPESCRIPT"].write_text("export const errorCodes = [] as const;\n", encoding="utf-8")

        code, err = self.run_main("--check")

        self.assertEqual(1, code)
        self.assertIn("error-codes.ts is out of date", err)


class RealRepositoryTests(unittest.TestCase):
    def test_the_real_sources_scan_without_problems_and_the_framework_codes_keep_their_status(self):
        result = catalog.scan(catalog.SRC, catalog.RELAYS, catalog.LEGACY_TITLES, catalog.LEGACY_FLAT)

        self.assertEqual([], result.problems)
        for code, status in {"request.invalid": 400, "auth.unauthenticated": 401, "route.not_found": 404, "server.unavailable": 503,
                             "account.insufficient_funds": 422, "idempotency.in_progress": 409, "rate_limited": 429}.items():
            self.assertIn(status, result.entries[code].statuses, code)


if __name__ == "__main__":
    unittest.main()
