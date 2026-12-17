"""Tests for scripts/pci-scope.py, the guard that keeps card numbers, security codes and track data out of contracts and logs.

The contract scenarios copy the real contracts into a throwaway directory, seed one with a card field and run the real script on it,
the way CI does, so the seeded contract must exit 1 and the untouched copy must exit 0.
"""
import copy
import importlib.util
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts" / "pci-scope.py"
REAL_CONTRACTS = ROOT / "contracts" / "openapi"

spec = importlib.util.spec_from_file_location("pci_scope", SCRIPT)
pci = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pci)

TEST_CARDS = [
    "4111111111111111",
    "4012888888881881",
    "5555555555554444",
    "2223003122003222",
    "378282246310005",
    "6011111111111117",
    "3530111333300000",
    "30569309025904",
    "6200000000000005",
]


def run(*args, stdin=None):
    return subprocess.run([sys.executable, str(SCRIPT), *args], input=stdin, capture_output=True, text=True, cwd=ROOT)


class CardNumbers(unittest.TestCase):
    def test_every_network_test_card_is_found(self):
        for card in TEST_CARDS:
            with self.subTest(card=card[-4:]):
                self.assertEqual(pci.card_numbers(f"merchant {card} ok"), [card[-4:]])

    def test_spaced_and_hyphenated_numbers_are_found(self):
        self.assertEqual(pci.card_numbers("pay 4111 1111 1111 1111 now"), ["1111"])
        self.assertEqual(pci.card_numbers("pay 5555-5555-5555-4444 now"), ["4444"])

    def test_track_one_and_track_two_are_found(self):
        self.assertIn("track", pci.card_numbers("%B4111111111111111^DOE/JOHN^2512101000000000000000000000000?"))
        self.assertIn("track", pci.card_numbers(";4111111111111111=25121010000000000000?"))

    def test_numbers_that_are_not_cards_are_left_alone(self):
        for text in [
            "4111111111111112",
            "1234567812345670",
            "1765000000000",
            "638700000000000000",
            "0f8fad5b-d9cb-469f-a165-70867728950e",
            "ref-2026-12-16-0001",
            "net-000001 clr-net-000001",
            "411111111111",
            "12345678-1234-1234-4111-111111111111",
            "4111111111111111abcdef0123456789",
            "traceparent: 00-0af7651916cd43dd8448eb211c80319c-4111111111111111-01",
            '{"SpanId":"4111111111111111","ParentId":"5555555555554444"}',
            "span_id=4111111111111111",
            '"ident":"index-1-4555637201984433171","collectionIdent":"collection-0-4555637201984433171"',
            "collection-0--6204129988301577262",
        ]:
            with self.subTest(text=text):
                self.assertEqual(pci.card_numbers(text), [])

    def test_a_card_number_beside_a_storage_ident_is_still_found(self):
        self.assertEqual(pci.card_numbers("index-1-4555637201984433171 paid with 4111111111111111"), ["1111"])
        self.assertEqual(pci.card_numbers("reindex-1-4111111111111111"), ["1111"])

    def test_the_scan_prints_the_last_four_digits_never_the_number(self):
        result = run("scan", "-", stdin="ok\nmerchant 4111111111111111\n")
        self.assertEqual(result.returncode, 1)
        self.assertIn("-:2: card data (number ending 1111)", result.stdout)
        self.assertNotIn("4111111111111111", result.stdout + result.stderr)

    def test_a_clean_text_passes_the_scan(self):
        result = run("scan", "-", stdin="POST /accounts/1/card-purchases 200 merchant=Padaria Central\n")
        self.assertEqual(result.returncode, 0, result.stdout)


class Contracts(unittest.TestCase):
    def setUp(self):
        self.directory = pathlib.Path(tempfile.mkdtemp())
        for path in REAL_CONTRACTS.glob("*.json"):
            shutil.copy(path, self.directory / path.name)
        self.accounts = self.directory / "accounts.json"
        self.doc = json.loads(self.accounts.read_text())

    def tearDown(self):
        shutil.rmtree(self.directory)

    def seed(self, mutate):
        doc = copy.deepcopy(self.doc)
        mutate(doc)
        self.accounts.write_text(json.dumps(doc))
        return run("contracts", str(self.directory))

    def test_the_real_contracts_pass(self):
        result = run("contracts", str(self.directory))
        self.assertEqual(result.returncode, 0, result.stdout)

    def test_a_contract_seeded_with_card_number_fails(self):
        def mutate(doc):
            doc["components"]["schemas"]["CardPurchaseRequest"]["properties"]["cardNumber"] = {"type": "string"}

        result = self.seed(mutate)
        self.assertEqual(result.returncode, 1)
        self.assertIn("accounts /components/schemas/CardPurchaseRequest/properties/cardNumber", result.stdout)

    def test_every_spelling_of_card_data_fails(self):
        for name in ["pan", "PAN", "card_number", "cvv", "CVC2", "securityCode", "track2", "trackData", "pinBlock", "customerCardNumber"]:
            with self.subTest(name=name):
                result = self.seed(lambda doc: doc["components"]["schemas"]["CardPurchaseRequest"]["properties"].update({name: {"type": "string"}}))
                self.assertEqual(result.returncode, 1, result.stdout)

    def test_a_card_parameter_fails(self):
        def mutate(doc):
            operation = next(iter(doc["paths"].values()))
            method = next(m for m in operation if m in ("get", "post", "put", "patch", "delete"))
            operation[method].setdefault("parameters", []).append({"in": "query", "name": "cvv", "schema": {"type": "string"}})

        result = self.seed(mutate)
        self.assertEqual(result.returncode, 1)
        self.assertIn("parameter cvv", result.stdout)

    def test_an_example_with_a_card_number_fails(self):
        def mutate(doc):
            doc["components"]["schemas"]["CardPurchaseRequest"]["properties"]["merchant"]["example"] = "4111 1111 1111 1111"

        result = self.seed(mutate)
        self.assertEqual(result.returncode, 1)
        self.assertIn("ending 1111", result.stdout)

    def test_names_that_only_look_alike_pass(self):
        def mutate(doc):
            doc["components"]["schemas"]["CardPurchaseRequest"]["properties"].update(
                {"span": {"type": "string"}, "company": {"type": "string"}, "panel": {"type": "string"}, "cardToken": {"type": "string"}})

        result = self.seed(mutate)
        self.assertEqual(result.returncode, 0, result.stdout)


if __name__ == "__main__":
    unittest.main()
