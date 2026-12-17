#!/usr/bin/env python3
"""Tests for the guards the guardrails job runs before anything is built or published.

Each guard is fed the real workflow with one gate loosened, or a small repository with one thing wrong, and has to say so. They need
git, bash, node and the docker CLI, which every runner has, and no running stack.
"""
import base64
import contextlib
import hashlib
import hmac
import importlib.util
import io
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True

ROOT = pathlib.Path(__file__).resolve().parent.parent.parent
SCRIPTS = ROOT / "scripts"
CI = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
DOCS = (ROOT / ".github" / "workflows" / "docs.yml").read_text(encoding="utf-8")
DEPLOY = (ROOT / ".github" / "workflows" / "deploy.yml").read_text(encoding="utf-8")
BASH = shutil.which("bash")


def load(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), SCRIPTS / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


guard = load("ci-test-coverage")
ci_ok = load("ci-ok")
action_scripts = load("action-scripts")
hygiene = load("workflow-hygiene")
invariants = load("ci-invariants")
trx = load("ci-trx-ran")
summary = load("ci-test-summary")
CODEQL = (ROOT / ".github" / "workflows" / "codeql.yml").read_text(encoding="utf-8")
cd_guard = load("cd-guard")


def swap(text, old, new):
    """Replaces a fragment that must be in the workflow exactly once, so a test cannot pass by changing nothing."""
    assert text.count(old) == 1, f"expected exactly one {old!r}, found {text.count(old)}"
    return text.replace(old, new)


def run(script, *arguments, cwd=ROOT, env=None):
    command = [BASH, str(SCRIPTS / script)] if script.endswith(".sh") else [sys.executable, str(SCRIPTS / script)]
    return subprocess.run([*command, *arguments], cwd=cwd, env=env, capture_output=True, text=True, check=False)


def git(repo, *arguments):
    identity = ["-c", "user.name=guards", "-c", "user.email=guards@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null"]
    return subprocess.run(["git", *identity, *arguments], cwd=repo, capture_output=True, text=True, check=True).stdout


def write(repo, name, content):
    path = pathlib.Path(repo) / name
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content, encoding="utf-8")


class AggregateVerdict(unittest.TestCase):
    def verdict(self, needs, **extra):
        env = {"GITHUB_JOB": "ci-ok", **extra}
        if needs is not None:
            env["NEEDS"] = needs if isinstance(needs, str) else json.dumps(needs)
        return run("ci-ok.py", env=env)

    def test_every_job_succeeded_is_green(self):
        done = self.verdict({"images": {"result": "success", "outputs": {}}, "checks": {"result": "success"}})

        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("all 2 jobs succeeded", done.stdout)

    def test_any_result_other_than_success_is_red_and_names_the_job(self):
        for result in ("failure", "cancelled", "skipped"):
            with self.subTest(result=result):
                done = self.verdict({"images": {"result": "success"}, "e2e": {"result": result}, "checks": {"result": "success"}})

                self.assertEqual(done.returncode, 1)
                self.assertIn("ci-ok: not green: e2e", done.stderr)
                self.assertNotIn("images", done.stderr)

    def test_nothing_to_judge_is_red(self):
        for needs in (None, "", "{}", "[]", "not json", "null", '"success"'):
            with self.subTest(needs=needs):
                done = self.verdict(needs)

                self.assertEqual(done.returncode, 1)
                self.assertIn("nothing was judged", done.stderr)

    def test_a_job_without_a_result_is_red(self):
        for entry in ({}, {"result": ""}, {"result": None}, "success", None):
            with self.subTest(entry=entry):
                done = self.verdict({"images": {"result": "success"}, "checks": entry})

                self.assertEqual(done.returncode, 1)
                self.assertIn("not green: checks", done.stderr)

    def test_the_run_summary_lists_each_job_with_its_result(self):
        with tempfile.TemporaryDirectory() as folder:
            summary = pathlib.Path(folder) / "summary.md"
            self.verdict({"images": {"result": "success"}, "e2e": {"result": "failure"}}, GITHUB_STEP_SUMMARY=str(summary))

            self.assertEqual(summary.read_text(encoding="utf-8"), "| Job | Result |\n|---|---|\n| `e2e` | failure |\n| `images` | success |\n")

    def test_the_job_name_comes_from_the_workflow(self):
        done = run("ci-ok.py", env={"GITHUB_JOB": "docs-ok", "NEEDS": json.dumps({"study": {"result": "failure"}})})

        self.assertIn("docs-ok: not green: study", done.stderr)


class PipelineGraph(unittest.TestCase):
    def ci(self, text):
        return guard.image_problems(text) + guard.guardrail_problems(text) + guard.gate_problems(text, "ci.yml", "ci-ok", "promote")

    def docs(self, text):
        return guard.gate_problems(text, "docs.yml", "docs-ok", "deploy")

    def assertOneProblem(self, problems, fragment):
        self.assertEqual(len(problems), 1, problems)
        self.assertIn(fragment, problems[0])

    def test_the_real_workflows_keep_every_gate(self):
        self.assertEqual(self.ci(CI), [])
        self.assertEqual(self.docs(DOCS), [])

    def test_the_guard_itself_passes_on_the_repository(self):
        done = run("ci-test-coverage.py")

        self.assertEqual(done.returncode, 0, done.stdout)
        self.assertIn("problems found: 0", done.stdout)

    def test_ci_ok_has_to_wait_for_every_job_except_promote(self):
        for job in ("guardrails", "images", "supply-chain", "checks", "build-and-unit", "web-bundle", "integration", "contracts-and-front", "e2e", "onboarding", "docs-live", "docs-image", "vps-boot", "dependency-review"):
            with self.subTest(job=job):
                names = [name for name in ("guardrails", "images", "supply-chain", "checks", "build-and-unit", "web-bundle", "integration", "contracts-and-front", "e2e", "onboarding", "docs-live", "docs-image", "vps-boot", "dependency-review") if name != job]
                broken = swap(CI, "    needs: [guardrails, images, supply-chain, checks, build-and-unit, web-bundle, integration, contracts-and-front, e2e, onboarding, docs-live, docs-image, vps-boot, dependency-review]\n", f"    needs: [{', '.join(names)}]\n")

                self.assertOneProblem(self.ci(broken), f"ci-ok does not wait for {job}")

    def test_a_new_job_that_ci_ok_does_not_wait_for_is_reported(self):
        broken = swap(CI, "\n  ci-ok:\n", "\n  licenses:\n    runs-on: ubuntu-latest\n    steps:\n      - run: make licenses\n\n  ci-ok:\n")

        problems = self.ci(broken)

        self.assertEqual(len(problems), 2, problems)
        self.assertIn("ci-ok does not wait for licenses", problems[0])
        self.assertIn("promote does not wait for licenses", problems[1])

    def test_a_job_id_the_guard_cannot_read_is_refused_instead_of_joining_the_job_above(self):
        for key in ("web_bundle:", "Licenses:", "extra: # note", "'quoted':"):
            with self.subTest(key=key):
                broken = swap(CI, "\n  ci-ok:\n", f"\n  {key}\n    runs-on: ubuntu-latest\n    steps:\n      - run: exit 1\n\n  ci-ok:\n")

                self.assertOneProblem(self.ci(broken), f"ci.yml has `{key}` under jobs, which the guard cannot read as a job")

    def test_an_unreadable_job_that_writes_packages_is_refused(self):
        broken = swap(CI, "\n  ci-ok:\n", "\n  push_more:\n    runs-on: ubuntu-latest\n    permissions:\n      packages: write\n    steps:\n      - run: docker push example\n\n  ci-ok:\n")

        self.assertOneProblem(self.ci(broken), "ci.yml has `push_more:` under jobs")

    def test_a_job_level_condition_over_more_than_one_line_is_refused(self):
        for condition in ("    if: >-\n      always()\n", "    if: |\n      always()\n", "    if: github.event_name != 'schedule' &&\n      always()\n", "    if: *gate\n"):
            with self.subTest(condition=condition):
                broken = swap(CI, "  images:\n    name: Build every image once and push it by commit\n", f"  images:\n{condition}    name: Build every image once and push it by commit\n")

                self.assertOneProblem(self.ci(broken), "job images in ci.yml writes its `if:` over more than one plain line")

    def test_a_job_level_needs_over_more_than_one_line_is_refused(self):
        for dependencies in ("    needs:\n      - guardrails\n", "    needs: [guardrails,\n      checks]\n"):
            with self.subTest(dependencies=dependencies):
                broken = swap(CI, "    needs: guardrails\n    runs-on: ubuntu-latest\n    permissions:\n", f"{dependencies}    runs-on: ubuntu-latest\n    permissions:\n")

                problems = self.ci(broken)

                self.assertTrue(any("job images in ci.yml writes its `needs:` over more than one plain line" in p for p in problems), problems)

    def test_a_docs_job_the_guard_cannot_read_is_refused_too(self):
        broken = swap(DOCS, "\n  docs-ok:\n", "\n  Extra:\n    runs-on: ubuntu-latest\n    steps:\n      - run: exit 1\n\n  docs-ok:\n")

        self.assertOneProblem(self.docs(broken), "docs.yml has `Extra:` under jobs")

    def test_write_all_counts_as_package_write(self):
        broken = swap(CI, "    name: Repository checks (seed, visuals, SLO, Kubernetes, Bicep, docs portal, guardrail tests)\n", "    name: Repository checks (seed, visuals, SLO, Kubernetes, Bicep, docs portal, guardrail tests)\n    permissions: write-all\n")

        self.assertOneProblem(self.ci(broken), "job checks can write packages but does not wait for guardrails")

    def test_package_write_is_found_however_it_is_spaced_or_quoted(self):
        for grant in ("    permissions:\n      packages:   write\n", "    permissions: { packages: write }\n", "    permissions:\n      'packages': 'write'\n"):
            with self.subTest(grant=grant):
                broken = swap(CI, "    name: Repository checks (seed, visuals, SLO, Kubernetes, Bicep, docs portal, guardrail tests)\n", f"    name: Repository checks (seed, visuals, SLO, Kubernetes, Bicep, docs portal, guardrail tests)\n{grant}")

                self.assertOneProblem(self.ci(broken), "job checks can write packages but does not wait for guardrails")

    def test_write_all_for_the_whole_workflow_is_refused(self):
        broken = swap(CI, "permissions:\n  contents: read\n  packages: read\n", "permissions: write-all\n")

        self.assertOneProblem(self.ci(broken), "grants packages: write to every job")

    def test_ci_ok_cannot_wait_for_promote(self):
        broken = swap(CI, "dependency-review]\n    runs-on: ubuntu-latest\n    timeout-minutes: 5", "dependency-review, promote]\n    runs-on: ubuntu-latest\n    timeout-minutes: 5")

        self.assertOneProblem(self.ci(broken), "ci-ok waits for promote")

    def test_ci_ok_runs_under_exactly_always(self):
        for condition in ("    if: ${{ !cancelled() }}\n", "    if: always() && github.event_name == 'push'\n", "    if: success() || failure()\n", ""):
            with self.subTest(condition=condition):
                broken = swap(CI, "    name: ci-ok\n    if: always()\n", f"    name: ci-ok\n{condition}")

                self.assertOneProblem(self.ci(broken), "ci-ok must run under exactly `if: always()`")

    def test_only_ci_ok_may_use_a_status_function(self):
        for job, function in (("images", "always()"), ("checks", "!cancelled()"), ("e2e", "failure()"), ("docs-image", "success() || failure()")):
            with self.subTest(job=job):
                broken = swap(CI, f"\n  {job}:\n", f"\n  {job}:\n    if: {function}\n")

                self.assertOneProblem(self.ci(broken), f"job {job} in ci.yml uses a status function")

    def test_ci_ok_has_to_judge_the_results_with_the_script(self):
        mutations = {
            "no results passed": ("          NEEDS: ${{ toJSON(needs) }}\n        run: python3 scripts/ci-ok.py\n", "          NEEDS: '{}'\n        run: python3 scripts/ci-ok.py\n"),
            "another command": ("        run: python3 scripts/ci-ok.py\n\n  promote:", "        run: echo every job passed\n\n  promote:"),
            "the verdict is ignored": ("        run: python3 scripts/ci-ok.py\n\n  promote:", "        run: python3 scripts/ci-ok.py || true\n\n  promote:"),
            "a second step": ("        run: python3 scripts/ci-ok.py\n\n  promote:", "        run: python3 scripts/ci-ok.py\n      - run: exit 0\n\n  promote:"),
        }
        for name, (old, new) in mutations.items():
            with self.subTest(name):
                self.assertOneProblem(self.ci(swap(CI, old, new)), "ci-ok must pass `NEEDS: ${{ toJSON(needs) }}` to `python3 scripts/ci-ok.py`")

    def test_promote_has_to_wait_for_ci_ok(self):
        broken = swap(CI, "dependency-review, ci-ok]\n", "dependency-review]\n")

        self.assertOneProblem(self.ci(broken), "promote does not wait for ci-ok")

    def test_a_manual_run_cannot_share_the_group_of_the_push_runs(self):
        broken = swap(CI, "  group: ci-${{ github.event_name }}-${{ github.ref }}\n", "  group: ci-${{ github.ref }}\n")

        self.assertOneProblem(self.ci(broken), "the concurrency group must carry `${{ github.event_name }}`")

    def test_promote_keeps_its_exact_condition(self):
        broken = swap(CI, "    if: github.event_name == 'push' && github.ref == 'refs/heads/main'\n", "    if: always() && github.event_name == 'push' && github.ref == 'refs/heads/main'\n")

        problems = self.ci(broken)

        self.assertEqual(len(problems), 2, problems)
        self.assertIn("promote must run under exactly", problems[0])
        self.assertIn("job promote in ci.yml uses a status function", problems[1])

    def test_a_job_that_writes_packages_waits_for_the_guardrails(self):
        broken = swap(CI, "    name: Build every image once and push it by commit\n    needs: guardrails\n", "    name: Build every image once and push it by commit\n")

        problems = self.ci(broken)

        self.assertEqual(len(problems), 2, problems)
        self.assertIn("job images can write packages but does not wait for guardrails", problems[0])
        self.assertIn("job supply-chain can write packages but does not wait for guardrails", problems[1])

    def test_waiting_for_the_guardrails_through_another_job_counts(self):
        through = swap(CI, "    needs: [guardrails, images, supply-chain, checks, build-and-unit, web-bundle, integration, contracts-and-front, e2e, onboarding, docs-live, docs-image, vps-boot, dependency-review, ci-ok]\n", "    needs: [images, supply-chain, checks, build-and-unit, web-bundle, integration, contracts-and-front, e2e, onboarding, docs-live, docs-image, vps-boot, dependency-review, ci-ok]\n")

        self.assertEqual(guard.guardrail_problems(through), [])
        self.assertIn("guardrails", guard.waits_for(guard.jobs(through), "promote"))

    def test_the_guardrails_job_runs_the_secret_scan(self):
        for replacement in ("        run: scripts/secret-scan.sh --staged\n", "        run: echo skipped\n"):
            with self.subTest(replacement=replacement):
                broken = swap(CI, "        run: scripts/secret-scan.sh --all\n", replacement)

                self.assertOneProblem(self.ci(broken), "the guardrails job does not run `scripts/secret-scan.sh --all`")

    def test_package_write_is_never_granted_to_the_whole_workflow(self):
        broken = swap(CI, "permissions:\n  contents: read\n  packages: read\n", "permissions:\n  contents: read\n  packages: write\n")

        self.assertOneProblem(self.ci(broken), "grants packages: write to every job")

    def test_continue_on_error_is_refused(self):
        broken = swap(CI, "      - name: Demo seed timeline meets its targets\n", "      - name: Demo seed timeline meets its targets\n        continue-on-error: true\n")

        self.assertOneProblem(self.ci(broken), "ci.yml uses continue-on-error")

    def test_docs_ok_keeps_the_same_rules(self):
        mutations = {
            "docs-ok does not wait for public": ("    name: docs-ok\n    if: always()\n    needs: [study, public]\n", "    name: docs-ok\n    if: always()\n    needs: [study]\n"),
            "docs-ok must run under exactly `if: always()`": ("    name: docs-ok\n    if: always()\n", "    name: docs-ok\n"),
            "docs-ok waits for deploy": ("    needs: [study, public]\n    runs-on: ubuntu-latest\n    timeout-minutes: 5", "    needs: [study, public, deploy]\n    runs-on: ubuntu-latest\n    timeout-minutes: 5"),
            "deploy does not wait for docs-ok": ("    needs: [study, public, docs-ok]\n", "    needs: [study, public]\n"),
            "job deploy in docs.yml uses a status function": ("    if: github.ref == 'refs/heads/main' && vars.PAGES_ENABLED == 'true'\n", "    if: always() && github.ref == 'refs/heads/main' && vars.PAGES_ENABLED == 'true'\n"),
            "docs-ok must pass `NEEDS: ${{ toJSON(needs) }}`": ("        run: python3 scripts/ci-ok.py\n", "        run: 'true'\n"),
        }
        for fragment, (old, new) in mutations.items():
            with self.subTest(fragment):
                self.assertOneProblem(self.docs(swap(DOCS, old, new)), fragment)


class SupplyChain(unittest.TestCase):
    SIGNER = "    name: Sign every pushed image keylessly, attest its SBOM and verify both\n    needs: images\n"
    VERIFY = 'scripts/verify-signatures.sh --repo "$GITHUB_REPOSITORY" --ref refs/heads/main --sha "$GITHUB_SHA"'

    def assertOneProblem(self, problems, fragment):
        self.assertEqual(len(problems), 1, problems)
        self.assertIn(fragment, problems[0])

    def test_the_real_workflow_signs_and_verifies(self):
        self.assertEqual(guard.supply_chain_problems(CI), [])

    def test_only_the_signing_job_holds_an_oidc_token(self):
        broken = swap(CI, "    permissions:\n      contents: read\n      packages: write\n    timeout-minutes: 20\n", "    permissions:\n      contents: read\n      packages: write\n      id-token: write\n    timeout-minutes: 20\n")

        self.assertOneProblem(guard.supply_chain_problems(broken), "job images can mint an OIDC token")

    def test_an_oidc_token_for_the_whole_workflow_is_refused(self):
        broken = swap(CI, "permissions:\n  contents: read\n  packages: read\n", "permissions:\n  contents: read\n  packages: read\n  id-token: write\n")

        self.assertOneProblem(guard.supply_chain_problems(broken), "grants id-token: write to every job")

    def test_a_comment_that_mentions_the_scope_grants_nothing(self):
        self.assertIn("(id-token: write)", CI[: CI.index("\njobs:\n")])
        self.assertEqual(guard.supply_chain_problems(CI), [])

    def test_the_signing_job_has_to_sign_attest_and_verify(self):
        for piece in guard.SIGNING:
            with self.subTest(piece=piece):
                signer = guard.jobs(CI)["supply-chain"]
                broken = CI.replace(signer, signer.replace(piece, "true"))

                self.assertOneProblem(guard.supply_chain_problems(broken), f"supply-chain lacks `{piece}`")

    def test_the_signing_job_waits_for_the_images(self):
        broken = swap(CI, self.SIGNER, self.SIGNER.replace("needs: images", "needs: guardrails"))

        self.assertOneProblem(guard.supply_chain_problems(broken), "supply-chain does not wait for the images job")

    def test_promote_has_to_verify_the_signatures(self):
        promote = guard.jobs(CI)["promote"]
        broken = CI.replace(promote, promote.replace(self.VERIFY, "echo skipped"))

        self.assertOneProblem(guard.supply_chain_problems(broken), "promote does not run")

    def test_promote_has_to_verify_before_it_writes_release_json(self):
        promote = guard.jobs(CI)["promote"]
        write = '          cp "$RUNNER_TEMP/candidate/release.json" release.json\n'
        moved = promote.replace(write, "").replace("          mapfile -t refs", write + "          mapfile -t refs", 1)
        self.assertNotEqual(moved, promote)

        self.assertOneProblem(guard.supply_chain_problems(CI.replace(promote, moved)), "promote writes release.json before it verifies")

    def test_promote_cannot_make_the_check_optional(self):
        promote = guard.jobs(CI)["promote"]
        broken = CI.replace(promote, promote.replace("scripts/verify-signatures.sh --repo", "scripts/verify-signatures.sh --optional --repo"))

        problems = guard.supply_chain_problems(broken)

        self.assertEqual(len(problems), 2, problems)
        self.assertIn("promote does not run", problems[0])
        self.assertIn("--optional", problems[1])

    def test_ci_ok_and_promote_wait_for_the_signing_job(self):
        broken = swap(CI, "    needs: [guardrails, images, supply-chain, checks, build-and-unit, web-bundle, integration, contracts-and-front, e2e, onboarding, docs-live, docs-image, vps-boot, dependency-review, ci-ok]\n", "    needs: [guardrails, images, checks, build-and-unit, web-bundle, integration, contracts-and-front, e2e, onboarding, docs-live, docs-image, vps-boot, dependency-review, ci-ok]\n")

        problems = guard.gate_problems(broken, "ci.yml", "ci-ok", "promote")

        self.assertEqual(problems, ["promote does not wait for supply-chain"])


class ActionScripts(unittest.TestCase):
    ACTION = (
        "runs:\n"
        "  using: composite\n"
        "  steps:\n"
        "    - name: first\n"
        "      shell: bash\n"
        "      run: |\n"
        "        if true; then\n"
        "          echo one\n"
        "\n"
        "        fi\n"
        "    - shell: bash\n"
        "      run: make up-infra\n"
        "    - run: |-\n"
        "        echo three\n"
        "      shell: bash\n"
    )

    def test_each_script_keeps_its_text_and_its_line_in_the_file(self):
        found = list(action_scripts.scripts(self.ACTION))

        self.assertEqual(found, [(7, ["if true; then", "  echo one", "", "fi"]), (12, ["make up-infra"]), (14, ["echo three"])])

    def test_an_interpolated_expression_is_refused_with_its_line(self):
        action = self.ACTION.replace("          echo one\n", "          echo \"${{ inputs.stack }}\"\n")

        self.assertEqual(action_scripts.problems("a/action.yml", action), ['a/action.yml:8: the script interpolates an expression; pass the value through env: and read "$NAME"'])

    def test_an_expression_in_env_is_fine(self):
        action = self.ACTION.replace("      shell: bash\n      run: |\n", "      shell: bash\n      env:\n        STACK: ${{ inputs.stack }}\n      run: |\n")

        self.assertEqual(action_scripts.problems("a/action.yml", action), [])

    def test_a_shell_other_than_bash_is_refused(self):
        action = self.ACTION.replace("    - shell: bash\n      run: make up-infra\n", "    - shell: python\n      run: print(1)\n")

        self.assertEqual(action_scripts.problems("a/action.yml", action), ["a/action.yml: `shell: python` is not bash, and only bash steps are checked"])

    def test_a_folded_script_is_refused_because_its_lines_would_be_joined(self):
        with self.assertRaises(ValueError):
            list(action_scripts.scripts("    - shell: bash\n      run: >\n        echo one\n        echo two\n"))

    def test_the_real_actions_read_every_input_from_env(self):
        for action in sorted((ROOT / ".github" / "actions").glob("*/action.yml")):
            with self.subTest(action=action.parent.name):
                text = action.read_text(encoding="utf-8")

                self.assertEqual(action_scripts.problems(action.name, text), [])
                self.assertGreater(len(list(action_scripts.scripts(text))), 0)


class DeployWorkflowGuard(unittest.TestCase):
    """The workflow that holds the production key, loosened one rule at a time."""

    GATE_LINE = "    if: " + cd_guard.GATE + "\n"
    STEP = "        run: bash scripts/cd-deploy.sh\n"

    def assertOneProblem(self, text, fragment):
        problems = cd_guard.problems_in(text)
        self.assertEqual(len(problems), 1, problems)
        self.assertIn(fragment, problems[0])

    def test_the_real_deploy_workflow_passes_both_guards(self):
        self.assertEqual(cd_guard.problems_in(DEPLOY), [])
        self.assertEqual(hygiene.problems_in(".github/workflows/deploy.yml", DEPLOY, True), [])
        done = run("cd-guard.py")
        self.assertEqual(done.returncode, 0, done.stdout + done.stderr)

    def test_a_missing_deploy_workflow_fails(self):
        with tempfile.TemporaryDirectory() as folder:
            done = run("cd-guard.py", folder)

        self.assertEqual(done.returncode, 1)
        self.assertIn(".github/workflows/deploy.yml is missing", done.stdout)

    def test_a_push_or_pull_request_trigger_is_refused(self):
        for trigger in ("  push:\n    branches: [main]\n", "  pull_request_target:\n", "  schedule:\n    - cron: '0 3 * * *'\n"):
            with self.subTest(trigger=trigger.split(":")[0].strip()):
                broken = swap(DEPLOY, "  workflow_dispatch:\n", trigger + "  workflow_dispatch:\n")
                self.assertOneProblem(broken, "would run the deploy job for an event that never passed CI")

    def test_a_workflow_run_of_another_workflow_or_branch_is_refused(self):
        self.assertOneProblem(swap(DEPLOY, "    workflows: [ci]\n", "    workflows: [docs]\n"), "`workflows: [ci]`")
        self.assertOneProblem(swap(DEPLOY, "    branches: [main]\n", "    branches: ['**']\n"), "`branches: [main]`")
        self.assertOneProblem(swap(DEPLOY, "    types: [completed]\n", "    types: [requested]\n"), "`types: [completed]`")

    def test_every_clause_of_the_gate_is_required(self):
        clauses = ["vars.LAB_CD == 'on' && ", "github.event.workflow_run.conclusion == 'success' && ", "github.event.workflow_run.event == 'push' && ",
                   "github.event.workflow_run.head_branch == 'main' && ", " && github.event.workflow_run.head_repository.full_name == github.repository",
                   " && github.ref == 'refs/heads/main'"]
        for clause in clauses:
            with self.subTest(clause=clause.strip(" &")):
                loosened = swap(DEPLOY, self.GATE_LINE, "    if: " + cd_guard.GATE.replace(clause, "", 1) + "\n")
                self.assertOneProblem(loosened, "has to carry exactly the gate")

    def test_a_gate_on_two_lines_or_no_gate_is_refused(self):
        self.assertOneProblem(swap(DEPLOY, self.GATE_LINE, "    if: >-\n      " + cd_guard.GATE + "\n"), "has to carry exactly the gate")
        self.assertOneProblem(swap(DEPLOY, self.GATE_LINE, ""), "has to carry exactly the gate")

    def test_a_job_outside_the_production_environment_is_refused(self):
        self.assertOneProblem(swap(DEPLOY, "      name: production\n", "      name: staging\n"), "has to run in the production environment")
        self.assertEqual(cd_guard.problems_in(swap(DEPLOY, "    environment:\n      name: production\n      url: https://lab.mocktstudio.com\n", "    environment: production\n")), [])

    def test_permissions_beyond_contents_read_are_refused(self):
        self.assertOneProblem(swap(DEPLOY, "permissions:\n  contents: read\n", "permissions:\n  contents: read\n  actions: read\n"), "exactly `contents: read`")
        self.assertOneProblem(swap(DEPLOY, "    timeout-minutes: 45\n", "    timeout-minutes: 45\n    permissions:\n      id-token: write\n"), "asks for its own permissions")

    def test_a_concurrency_that_cancels_or_another_group_is_refused(self):
        self.assertOneProblem(swap(DEPLOY, "  cancel-in-progress: false\n", "  cancel-in-progress: true\n"), "`group: deploy-production` with `cancel-in-progress: false`")
        self.assertOneProblem(swap(DEPLOY, "  group: deploy-production\n", "  group: deploy-${{ github.run_id }}\n"), "`group: deploy-production` with `cancel-in-progress: false`")

    def test_an_expression_inside_a_run_script_is_refused(self):
        self.assertOneProblem(swap(DEPLOY, self.STEP, "        run: bash scripts/cd-deploy.sh \"${{ inputs.sha }}\"\n"), "inside a run script")
        self.assertOneProblem(swap(DEPLOY, self.STEP, "        run: |\n          echo \"${{ github.event.workflow_run.head_commit.message }}\"\n          bash scripts/cd-deploy.sh\n"), "inside a run script")

    def test_a_direct_call_to_the_server_is_refused(self):
        for command in ("ssh \"$LAB_CD_TARGET\" id", "rsync -a web/ \"$LAB_CD_TARGET\":/srv", "true && scp key \"$LAB_CD_TARGET\":"):
            with self.subTest(command=command.split()[0]):
                broken = swap(DEPLOY, self.STEP, "        run: |\n          " + command + "\n          bash scripts/cd-deploy.sh\n")
                self.assertOneProblem(broken, "calls the server directly")

    def test_another_secret_or_a_secret_outside_env_is_refused(self):
        self.assertOneProblem(swap(DEPLOY, "secrets.VPS_TARGET", "secrets.GHCR_TOKEN"), "secret GHCR_TOKEN is not one of")
        self.assertOneProblem(swap(DEPLOY, "          LAB_CD_TARGET: ${{ secrets.VPS_TARGET }}\n", "          LAB_CD_TARGET: ${{ toJSON(secrets) }}\n"), "may only be read as a whole env value")

    def test_continue_on_error_is_refused(self):
        self.assertOneProblem(swap(DEPLOY, self.STEP, self.STEP + "        continue-on-error: true\n"), "continue-on-error")


class WorkflowHygiene(unittest.TestCase):
    CHECKOUT = "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n        with:\n          persist-credentials: false\n"

    def workflow(self, text, path=".github/workflows/ci.yml"):
        return hygiene.problems_in(path, text, path.startswith(".github/workflows/"))

    def assertOneProblem(self, problems, fragment):
        self.assertEqual(len(problems), 1, problems)
        self.assertIn(fragment, problems[0])

    def test_every_workflow_and_action_in_the_repository_passes(self):
        done = run("workflow-hygiene.py")

        self.assertEqual(done.returncode, 0, done.stdout + done.stderr)
        self.assertIn("problems found: 0", done.stdout)

    def test_a_workflow_or_an_action_ending_in_yaml_is_read_and_refused(self):
        """GitHub runs .yaml exactly like .yml, so a file the guard skipped for its extension would dodge every rule."""
        loose = "on: push\npermissions: write-all\njobs:\n  build:\n    runs-on: ubuntu-latest\n    steps:\n      - uses: actions/checkout@v4\n"
        action = "runs:\n  using: composite\n  steps:\n    - uses: actions/upload-artifact@v4\n"
        with tempfile.TemporaryDirectory() as folder:
            shutil.copytree(ROOT / ".github", pathlib.Path(folder) / ".github")
            clean = run("workflow-hygiene.py", folder)
            write(folder, ".github/workflows/loose.yaml", loose)
            write(folder, ".github/actions/loose/action.yaml", action)
            done = run("workflow-hygiene.py", folder)

        self.assertEqual(clean.returncode, 0, clean.stdout + clean.stderr)
        self.assertEqual(done.returncode, 1, done.stdout)
        for expected in (".github/workflows/loose.yaml:7: `actions/checkout@v4` is not pinned",
                         ".github/workflows/loose.yaml:7: actions/checkout without `persist-credentials: false`",
                         ".github/workflows/loose.yaml:4: job build has no `timeout-minutes:`",
                         ".github/workflows/loose.yaml:2: workflow-level `permissions: write-all`",
                         ".github/actions/loose/action.yaml:4: `actions/upload-artifact@v4` is not pinned",
                         ".github/dependabot.yml does not watch github-actions in /.github/actions/loose"):
            self.assertIn(expected, done.stdout)
        self.assertIn("problems found: 6", done.stdout)

    def test_the_real_ci_and_docs_workflows_pass(self):
        self.assertEqual(self.workflow(CI), [])
        self.assertEqual(self.workflow(DOCS, ".github/workflows/docs.yml"), [])

    def test_an_action_on_a_tag_is_refused(self):
        broken = swap(CI, self.CHECKOUT + "      - name: No secret in the repository\n", "      - uses: actions/checkout@v4\n        with:\n          persist-credentials: false\n      - name: No secret in the repository\n")

        self.assertOneProblem(self.workflow(broken), "`actions/checkout@v4` is not pinned to a full commit SHA")

    def test_a_pin_without_the_release_in_a_comment_is_refused(self):
        broken = swap(CI, "        id: bake\n        if: steps.mode.outputs.push == 'true'\n        uses: docker/bake-action@59cb1203cd42bcefd40a1b6d73b589e48c86040e # v7.5.0\n", "        id: bake\n        if: steps.mode.outputs.push == 'true'\n        uses: docker/bake-action@5be5f02ff8819ecd3092ea6b2e6261c31774f2b4\n")

        self.assertOneProblem(self.workflow(broken), "does not say which release the SHA is")

    def test_a_short_sha_is_not_a_pin(self):
        broken = swap(CI, "        id: bake\n        if: steps.mode.outputs.push == 'true'\n        uses: docker/bake-action@59cb1203cd42bcefd40a1b6d73b589e48c86040e # v7.5.0\n", "        id: bake\n        if: steps.mode.outputs.push == 'true'\n        uses: docker/bake-action@5be5f02 # v6.10.0\n")

        self.assertOneProblem(self.workflow(broken), "not pinned to a full commit SHA")

    def test_local_actions_and_images_by_digest_need_no_commit(self):
        image = "docker://alpine@sha256:" + "a" * 64
        fine = swap(CI, "      - name: No secret in the repository\n", f"      - uses: {image}\n      - name: No secret in the repository\n")

        self.assertEqual(self.workflow(fine), [])
        self.assertOneProblem(self.workflow(fine.replace(image, "docker://alpine:3")), "not pinned by image digest")

    def test_a_composite_action_is_held_to_the_same_pins(self):
        action = (ROOT / ".github" / "actions" / "lab-logs" / "action.yml").read_text(encoding="utf-8")
        broken = action.replace("actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9 # v7.0.2", "actions/upload-artifact@v7")

        self.assertEqual(self.workflow(action, ".github/actions/lab-logs/action.yml"), [])
        self.assertOneProblem(self.workflow(broken, ".github/actions/lab-logs/action.yml"), "`actions/upload-artifact@v7` is not pinned")

    def test_a_checkout_that_keeps_the_token_is_refused(self):
        broken = swap(CI, self.CHECKOUT + "      - name: No secret in the repository\n", "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n      - name: No secret in the repository\n")

        self.assertOneProblem(self.workflow(broken), "actions/checkout without `persist-credentials: false`")

    def test_persist_credentials_true_or_on_another_step_does_not_count(self):
        kept = swap(CI, self.CHECKOUT + "      - name: No secret in the repository\n", "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n        with:\n          persist-credentials: true\n      - name: No secret in the repository\n")
        elsewhere = swap(CI, self.CHECKOUT + "      - name: No secret in the repository\n        run: scripts/secret-scan.sh --all\n", "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n      - name: No secret in the repository\n        with:\n          persist-credentials: false\n        run: scripts/secret-scan.sh --all\n")

        self.assertOneProblem(self.workflow(kept), "persist-credentials: false")
        self.assertOneProblem(self.workflow(elsewhere), "persist-credentials: false")

    def test_a_checkout_with_a_condition_before_its_with_still_counts(self):
        self.assertIn("      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n        if: steps.mode.outputs.push == 'true'\n        with:\n          persist-credentials: false\n", CI)
        self.assertEqual(self.workflow(CI), [])

    def test_a_job_without_a_timeout_is_refused(self):
        broken = swap(CI, "    name: Build and unit tests\n    runs-on: ubuntu-latest\n    timeout-minutes: 15\n", "    name: Build and unit tests\n    runs-on: ubuntu-latest\n")

        self.assertOneProblem(self.workflow(broken), "job build-and-unit has no `timeout-minutes:`")

    def test_a_step_timeout_does_not_stand_in_for_the_job_timeout(self):
        broken = swap(CI, "    name: Build and unit tests\n    runs-on: ubuntu-latest\n    timeout-minutes: 15\n", "    name: Build and unit tests\n    runs-on: ubuntu-latest\n")
        broken = swap(broken, "      - run: dotnet build EventSourcingLab.sln --nologo -warnaserror\n", "      - run: dotnet build EventSourcingLab.sln --nologo -warnaserror\n        timeout-minutes: 15\n")

        self.assertOneProblem(self.workflow(broken), "job build-and-unit has no `timeout-minutes:`")

    def test_a_write_scope_for_the_whole_workflow_is_refused(self):
        for grant in ("  packages: write\n", "  pages: write\n", "  id-token: write\n"):
            with self.subTest(grant=grant):
                broken = swap(DOCS, "permissions:\n  contents: read\n", "permissions:\n  contents: read\n" + grant)

                self.assertOneProblem(self.workflow(broken, ".github/workflows/docs.yml"), f"workflow-level `{grant.strip()}` reaches every job")

    def test_write_all_or_no_permissions_block_is_refused(self):
        self.assertOneProblem(self.workflow(swap(DOCS, "permissions:\n  contents: read\n", "permissions: write-all\n"), ".github/workflows/docs.yml"), "`permissions: write-all` grants more than read")
        self.assertOneProblem(self.workflow(swap(DOCS, "permissions:\n  contents: read\n", ""), ".github/workflows/docs.yml"), "no workflow-level `permissions:`")

    def test_a_job_may_raise_its_own_permissions(self):
        self.assertIn("    permissions:\n      pages: write\n      id-token: write\n", DOCS)
        self.assertEqual(self.workflow(DOCS, ".github/workflows/docs.yml"), [])

    def test_a_job_that_takes_every_scope_at_once_is_refused(self):
        """A job-level write-all would hand the job every write scope, the ones it never uses included."""
        job = "    name: Build and unit tests\n    runs-on: ubuntu-latest\n    timeout-minutes: 15\n"
        broken = swap(CI, job, job + "    permissions: write-all\n")

        self.assertOneProblem(self.workflow(broken), "job build-and-unit has `permissions: write-all`; name each scope it writes instead")
        self.assertEqual(self.workflow(swap(CI, job, job + "    permissions: read-all\n")), [])

    def test_a_job_scope_is_still_checked_when_the_workflow_grants_read_all(self):
        top = swap(DOCS, "permissions:\n  contents: read\n", "permissions: read-all\n")
        broken = swap(top, "    permissions:\n      pages: write\n      id-token: write\n", "    permissions: write-all\n")

        self.assertEqual(self.workflow(top, ".github/workflows/docs.yml"), [])
        self.assertOneProblem(self.workflow(broken, ".github/workflows/docs.yml"), "has `permissions: write-all`")


class Dependabot(unittest.TestCase):
    CONFIG = (ROOT / ".github" / "dependabot.yml").read_text(encoding="utf-8")

    def problems(self, config=None, extra=()):
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder)
            for manifest in ("Directory.Packages.props", "clients/web/package.json", "clients/web/Dockerfile", "src/Services/Dockerfile", ".github/actions/lab-env/action.yml", *extra):
                write(root, manifest, "")
            write(root, "node_modules/left-pad/package.json", "")
            write(root, ".github/dependabot.yml", self.CONFIG if config is None else config)
            return hygiene.dependabot_problems(root)

    def assertOneProblem(self, problems, fragment):
        self.assertEqual(len(problems), 1, problems)
        self.assertIn(fragment, problems[0])

    def test_the_real_configuration_watches_every_manifest_of_the_repository(self):
        self.assertEqual(hygiene.dependabot_problems(ROOT), [])
        self.assertEqual(self.problems(), [])

    def test_a_manifest_in_a_folder_nobody_watches_is_reported(self):
        cases = {
            "tools/cli/package.json": "does not watch npm in /tools/cli",
            "tools/worker/Dockerfile": "does not watch docker in /tools/worker",
            ".github/actions/new-one/action.yml": "does not watch github-actions in /.github/actions/new-one",
        }
        for manifest, fragment in cases.items():
            with self.subTest(manifest=manifest):
                self.assertOneProblem(self.problems(extra=(manifest,)), fragment)

    def test_a_manifest_inside_a_hidden_folder_other_than_github_is_not_a_repository_manifest(self):
        hidden = (".cache/tool/package.json", ".worktrees/copy/clients/other/Dockerfile", ".local/action.yml")

        self.assertEqual(self.problems(extra=hidden), [])

    def test_every_ecosystem_has_to_be_watched(self):
        for ecosystem in ("nuget", "npm", "docker", "github-actions"):
            with self.subTest(ecosystem=ecosystem):
                broken = swap(self.CONFIG, f"  - package-ecosystem: {ecosystem}\n", "  - package-ecosystem: bundler\n")

                self.assertOneProblem(self.problems(broken), f"does not watch {ecosystem}")

    def test_a_schedule_other_than_weekly_is_reported(self):
        broken = self.CONFIG.replace("interval: weekly", "interval: daily", 1)

        self.assertOneProblem(self.problems(broken), "checks nuget on another schedule than weekly")

    def test_updates_have_to_be_grouped(self):
        broken = swap(self.CONFIG, "    groups:\n      npm:\n        patterns: [\"*\"]\n", "")

        self.assertOneProblem(self.problems(broken), "does not group every npm update")

    def test_a_missing_configuration_is_reported(self):
        with tempfile.TemporaryDirectory() as folder:
            self.assertOneProblem(hygiene.dependabot_problems(pathlib.Path(folder)), "dependabot.yml is missing")


class CiInvariants(unittest.TestCase):
    def test_a_balanced_book_in_every_tenant_passes(self):
        answers = {t: (200, {"tenantId": t, "balanced": True, "sumMinor": 0, "balances": {}}) for t in invariants.TENANTS}

        self.assertEqual(invariants.trial_balance_problems(answers), [])

    def test_an_unbalanced_book_names_the_tenant(self):
        answers = {"uk": (200, {"balanced": True, "sumMinor": 0}), "us": (200, {"balanced": False, "sumMinor": 150})}

        self.assertEqual(invariants.trial_balance_problems(answers), ["the book of tenant us does not balance: balanced=False sumMinor=150"])

    def test_a_sum_other_than_zero_fails_even_when_flagged_balanced(self):
        self.assertEqual(len(invariants.trial_balance_problems({"br": (200, {"balanced": True, "sumMinor": 1})})), 1)

    def test_a_trial_balance_that_did_not_answer_fails_instead_of_passing_unseen(self):
        for status in (403, 500, "unreachable: refused"):
            with self.subTest(status=status):
                self.assertEqual(invariants.trial_balance_problems({"uk": (status, None)}), [f"the trial balance of tenant uk did not answer (HTTP {status})"])

    def test_an_unpublished_outbox_row_fails_and_an_empty_outbox_passes(self):
        self.assertEqual(invariants.outbox_problems([("orders", 0, 0.0), ("ledger", 0, 0.0)]), [])
        self.assertEqual(invariants.outbox_problems([("orders", 2, 75.4)]), ["the outbox of database orders still holds 2 unpublished rows, the oldest 75 s old"])

    def test_finding_no_outbox_or_no_dead_letter_topic_fails_instead_of_passing_unchecked(self):
        self.assertEqual(invariants.outbox_problems([]), ["no Postgres database has an outbox table, so no outbox was checked"])
        self.assertEqual(invariants.dead_letter_problems({}), ["no Kafka topic ends in .dlq, so no dead letter was checked"])

    def test_a_message_in_a_dead_letter_topic_fails(self):
        self.assertEqual(invariants.dead_letter_problems({"orders.events.dlq": 0}), [])
        self.assertEqual(invariants.dead_letter_problems({"orders.events.dlq": 0, "transfers.events.dlq": 1}), ["1 message(s) went to the dead-letter topic transfers.events.dlq"])

    def test_offsets_are_summed_per_topic_across_partitions(self):
        output = "orders.events.dlq:0:0\norders.events.dlq:1:3\ntransfers.events.dlq:0:2\nnoise line\n"

        self.assertEqual(invariants.parse_offsets(output), {"orders.events.dlq": 3, "transfers.events.dlq": 2})

    def test_the_operator_token_is_signed_with_the_key_and_scoped_to_the_tenant(self):
        token = invariants.operator_token("k" * 48, "uk")
        head, body, signature = token.split(".")
        claims = json.loads(base64.urlsafe_b64decode(body + "=" * (-len(body) % 4)))
        expected = base64.urlsafe_b64encode(hmac.new(b"k" * 48, f"{head}.{body}".encode(), hashlib.sha256).digest()).rstrip(b"=").decode()

        self.assertEqual((claims["role"], claims["tenant"], claims["aud"], claims["iss"]), ("operator", "uk", "lab", "lab-identity"))
        self.assertLessEqual(claims["exp"] - claims["iat"], 300)
        self.assertEqual(signature, expected)

    def test_the_stack_jobs_ask_after_their_traffic(self):
        for job in ("contracts-and-front", "e2e"):
            with self.subTest(job=job):
                text = guard.jobs(CI)[job]
                self.assertIn("run: python3 scripts/ci-invariants.py", text)
                self.assertGreater(text.index("ci-invariants.py"), max(text.find("make web-e2e-refresh"), text.find("npx playwright test")))

    def test_every_stack_job_keeps_its_full_logs_as_an_artifact_and_none_prints_a_tail(self):
        self.assertNotIn("logs --tail", CI)
        for job in ("integration", "contracts-and-front", "e2e", "docs-live", "vps-boot"):
            with self.subTest(job=job):
                self.assertIn("uses: ./.github/actions/lab-logs", guard.jobs(CI)[job])


class BrokerChaosRun(unittest.TestCase):
    """The broker chaos step runs a filtered, opted in suite, so a green exit code alone does not show that any chaos test ran."""

    RESULT = '<UnitTestResult testName="BrokerChaosTests.{name}" outcome="{outcome}" />'

    def report(self, *outcomes, counters=None):
        results = "".join(self.RESULT.format(name=f"T{i}", outcome=o) for i, o in enumerate(outcomes))
        executed = sum(1 for o in outcomes if o != "NotExecuted")
        passed = sum(1 for o in outcomes if o == "Passed")
        failed = sum(1 for o in outcomes if o == "Failed")
        counters = counters or f'total="{len(outcomes)}" executed="{executed}" passed="{passed}" failed="{failed}"'
        text = (
            '<?xml version="1.0" encoding="utf-8"?>\n'
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f"<Results>{results}</Results><ResultSummary outcome=\"Completed\"><Counters {counters} /></ResultSummary></TestRun>"
        )
        folder = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, folder)
        path = pathlib.Path(folder) / "broker-chaos.trx"
        path.write_text(text, encoding="utf-8")
        return str(path)

    def test_a_run_where_every_test_passed_is_green(self):
        done = run("ci-trx-ran.py", self.report("Passed", "Passed"))

        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("2 test(s) ran and passed", done.stdout)

    def test_a_filter_that_matched_nothing_is_red(self):
        done = run("ci-trx-ran.py", self.report())

        self.assertEqual(done.returncode, 1)
        self.assertIn("no test ran", done.stderr)

    def test_a_run_where_every_test_skipped_is_red(self):
        done = run("ci-trx-ran.py", self.report("NotExecuted", "NotExecuted"))

        self.assertEqual(done.returncode, 1)
        self.assertIn("no test ran", done.stderr)
        self.assertIn("2 test(s) did not pass, skipped included", done.stderr)

    def test_one_skipped_test_among_passing_ones_is_red(self):
        done = run("ci-trx-ran.py", self.report("Passed", "NotExecuted"))

        self.assertEqual(done.returncode, 1)
        self.assertIn("1 test(s) did not pass, skipped included", done.stderr)

    def test_a_failed_test_is_red(self):
        done = run("ci-trx-ran.py", self.report("Passed", "Failed"))

        self.assertEqual(done.returncode, 1)
        self.assertIn("1 test(s) failed", done.stderr)

    def test_a_missing_or_unreadable_file_is_red(self):
        folder = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, folder)
        broken = pathlib.Path(folder) / "broken.trx"
        broken.write_text("<TestRun", encoding="utf-8")
        for path in (str(pathlib.Path(folder) / "missing.trx"), str(broken)):
            with self.subTest(path=path):
                done = run("ci-trx-ran.py", path)

                self.assertEqual(done.returncode, 1)
                self.assertIn("cannot read", done.stderr)

    def test_the_chaos_step_has_to_check_its_results(self):
        verify = "          python3 scripts/ci-trx-ran.py /tmp/broker-chaos/broker-chaos.trx\n"
        folder = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, folder)
        workflow = pathlib.Path(folder) / "ci.yml"
        workflow.write_text(swap(CI, verify, ""), encoding="utf-8")
        original = guard.WORKFLOW
        guard.WORKFLOW = workflow
        self.addCleanup(setattr, guard, "WORKFLOW", original)

        with contextlib.redirect_stdout(io.StringIO()) as out:
            code = guard.main()

        self.assertEqual(code, 1)
        self.assertIn("runs its broker chaos tests without 'python3 scripts/ci-trx-ran.py", out.getvalue())
        self.assertIn("problems found: 1", out.getvalue())


def guard_on(test, workflow):
    """Runs the whole pipeline guard against a copy of ci.yml, and returns its exit code and what it printed."""
    folder = tempfile.mkdtemp()
    test.addCleanup(shutil.rmtree, folder)
    path = pathlib.Path(folder) / "ci.yml"
    path.write_text(workflow, encoding="utf-8")
    original = guard.WORKFLOW
    guard.WORKFLOW = path
    test.addCleanup(setattr, guard, "WORKFLOW", original)
    with contextlib.redirect_stdout(io.StringIO()) as out:
        code = guard.main()
    return code, out.getvalue()


class TestReports(unittest.TestCase):
    """Every integration run writes a TRX file of its own, and the unit job and each integration leg publish the summary and the files."""

    BFF = 'dotnet test tests/Integration/Lab.Bff.IntegrationTests --no-build --nologo --logger "trx;LogFileName=bff.trx" --results-directory TestResults/bff --collect "XPlat Code Coverage"\n'

    def test_the_real_workflow_passes(self):
        self.assertEqual(guard.report_problems(CI), [])

    def test_a_run_without_its_report_is_refused(self):
        code, out = guard_on(self, swap(CI, self.BFF, "dotnet test tests/Integration/Lab.Bff.IntegrationTests --no-build --nologo\n"))

        self.assertEqual(code, 1)
        self.assertIn("Lab.Bff.IntegrationTests --no-build --nologo` does not end with", out)
        self.assertIn("problems found: 1", out)

    def test_the_report_and_the_coverage_are_the_only_options_a_run_may_add(self):
        hidden = 'dotnet test tests/Integration/Lab.Bff.IntegrationTests --no-build --nologo --filter "Category=Fast" --logger "trx;LogFileName=bff.trx" --results-directory TestResults/bff --collect "XPlat Code Coverage"\n'
        code, out = guard_on(self, swap(CI, self.BFF, hidden))

        self.assertEqual(code, 1)
        self.assertIn("""is run with '--filter "Category=Fast"', which could leave gated tests out""", out)

    def test_coverage_is_optional_but_the_report_is_not(self):
        code, out = guard_on(self, swap(CI, self.BFF, self.BFF.replace(' --collect "XPlat Code Coverage"', "")))

        self.assertEqual(code, 0, out)

    def test_the_file_has_to_be_named_after_its_folder(self):
        code, out = guard_on(self, swap(CI, self.BFF, self.BFF.replace("LogFileName=bff.trx", "LogFileName=other.trx")))

        self.assertEqual(code, 1)
        self.assertIn("does not end with", out)

    def test_two_runs_cannot_share_a_folder(self):
        code, out = guard_on(self, swap(CI, self.BFF, self.BFF.replace("bff", "transfers").replace("Lab.Transfers", "Lab.Bff")))

        self.assertEqual(code, 1)
        self.assertIn("two runs write to TestResults/transfers", out)
        self.assertIn("problems found: 1", out)

    def test_each_job_writes_the_summary_and_keeps_the_files(self):
        for job, piece, fragment in (
            ("build-and-unit", '        run: python3 scripts/ci-test-summary.py --skips count "Build and unit tests"', "job build-and-unit does not write its test results"),
            ("integration", '          python3 scripts/ci-test-summary.py "$TITLE"', "job integration does not write its test results"),
            ("build-and-unit", "          name: test-results-unit\n          path: TestResults\n", "job build-and-unit does not keep TestResults"),
            ("integration", "          name: test-results-integration-${{ matrix.key }}\n          path: TestResults\n", "job integration does not keep TestResults"),
        ):
            with self.subTest(job=job, piece=piece):
                broken = swap(CI, piece, piece.replace("ci-test-summary", "ci-other").replace("TestResults\n", "Elsewhere\n", 1))

                problems = guard.report_problems(broken)

                self.assertEqual(len(problems), 1, problems)
                self.assertIn(fragment, problems[0])


class SecurityChecks(unittest.TestCase):
    """Dependency review gates each pull request through ci-ok, and CodeQL covers every language the repository holds."""

    STEP = "        if: github.event_name == 'pull_request'\n        uses: actions/dependency-review-action@"

    def assertOneProblem(self, problems, fragment):
        self.assertEqual(len(problems), 1, problems)
        self.assertIn(fragment, problems[0])

    def test_the_real_workflows_pass(self):
        self.assertEqual(guard.security_problems(CI, CODEQL), [])

    def test_ci_has_to_have_a_dependency_review_job(self):
        broken = swap(CI, "\n  dependency-review:\n", "\n  dependency-check:\n")

        self.assertOneProblem(guard.security_problems(broken, CODEQL), "ci.yml has no dependency-review job")

    def test_the_review_job_runs_on_every_event_and_only_its_step_is_conditional(self):
        broken = swap(CI, "\n  dependency-review:\n    name:", "\n  dependency-review:\n    if: github.event_name == 'pull_request'\n    name:")

        self.assertOneProblem(guard.security_problems(broken, CODEQL), "dependency-review has a job-level `if:`")

    def test_the_review_step_runs_on_pull_requests(self):
        for condition in ("", "        if: github.event_name == 'push'\n", "        if: always()\n"):
            with self.subTest(condition=condition):
                broken = swap(CI, self.STEP, condition + "        uses: actions/dependency-review-action@")

                self.assertOneProblem(guard.security_problems(broken, CODEQL), "the review step must run under exactly")

    def test_the_review_fails_on_high_or_lower(self):
        for severity in ("critical", "none"):
            with self.subTest(severity=severity):
                broken = swap(CI, "          fail-on-severity: high\n", f"          fail-on-severity: {severity}\n")

                self.assertOneProblem(guard.security_problems(broken, CODEQL), "must set `fail-on-severity` to high or lower")

    def test_codeql_has_to_exist(self):
        self.assertOneProblem(guard.security_problems(CI, None), "there is no .github/workflows/codeql.yml")

    def test_codeql_analyses_every_language(self):
        for language in ("csharp", "javascript-typescript", "python", "actions"):
            with self.subTest(language=language):
                languages = ", ".join(name for name in ("csharp", "javascript-typescript", "python", "actions") if name != language)
                broken = swap(CODEQL, "language: [csharp, javascript-typescript, python, actions]", f"language: [{languages}]")

                self.assertOneProblem(guard.security_problems(CI, broken), f"codeql.yml does not analyse {language}")

    def test_codeql_runs_weekly_with_the_full_suite_and_the_config_file(self):
        for piece, replacement, fragment in (
            ("  schedule:\n    - cron: ", "  merge_group:\n    - cron: ", "codeql.yml has no schedule"),
            ("          queries: security-and-quality\n", "          queries: security-extended\n", "security-and-quality suite"),
            ("          config-file: ./.github/codeql/codeql-config.yml\n", "", "must read .github/codeql/codeql-config.yml"),
        ):
            with self.subTest(piece=piece):
                self.assertOneProblem(guard.security_problems(CI, swap(CODEQL, piece, replacement)), fragment)

    def test_the_config_leaves_the_generated_client_out(self):
        self.assertIn("  - clients/typescript/src/generated\n", (ROOT / ".github" / "codeql" / "codeql-config.yml").read_text(encoding="utf-8"))


class TestSummary(unittest.TestCase):
    """The job summary names each failure and each skip, counts per assembly and merges coverage, and never decides the result itself."""

    def trx(self, folder, name, assembly, outcomes, messages=None):
        results = []
        for index, outcome in enumerate(outcomes):
            message = (messages or {}).get(index)
            error = f"<Output><ErrorInfo><Message>{message}</Message></ErrorInfo></Output>" if message else ""
            results.append(f'<UnitTestResult testName="{assembly}.T{index}" outcome="{outcome}">{error}</UnitTestResult>')
        counters = 'total="{0}" passed="{1}" failed="{2}" notExecuted="{3}"'.format(
            len(outcomes), outcomes.count("Passed"), outcomes.count("Failed"), outcomes.count("NotExecuted"))
        text = (
            '<?xml version="1.0" encoding="utf-8"?>\n<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            '<Times start="2026-01-01T10:00:00.1234567+00:00" finish="2026-01-01T10:00:02.6234567+00:00" />'
            f'<TestDefinitions><UnitTest storage="/x/{assembly.lower()}.dll"><TestMethod codeBase="/x/bin/{assembly}.dll" /></UnitTest></TestDefinitions>'
            f'<Results>{"".join(results)}</Results><ResultSummary outcome="Completed"><Counters {counters} /></ResultSummary></TestRun>'
        )
        path = pathlib.Path(folder) / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def cobertura(self, folder, name, lines, source=None, filename="C.cs", more=""):
        rows = "".join(
            f'<line number="{number}" hits="{hits}"' + (f' branch="True" condition-coverage="50% ({branch})"' if branch else ' branch="False"') + " />"
            for number, hits, branch in lines)
        sources = f"<sources><source>{source}</source></sources>" if source else ""
        text = (
            f'<coverage>{sources}<packages><package name="Lab.Ledger"><classes><class name="C" filename="{filename}"><lines>{rows}</lines></class>'
            f'{more}</classes></package></packages></coverage>')
        path = pathlib.Path(folder) / name / "coverage.cobertura.xml"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def folder(self, name):
        root = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, root)
        path = pathlib.Path(root) / name
        path.mkdir()
        return path

    def test_one_row_per_assembly_with_its_counts_and_time(self):
        suite = self.folder("unit")
        self.trx(suite, "a.trx", "Lab.Ledger.Tests", ["Passed", "Passed", "NotExecuted"])
        self.trx(suite, "b.trx", "Lab.Accounts.Tests", ["Passed"])

        done = run("ci-test-summary.py", "Unit", str(suite))

        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("| unit | Lab.Ledger.Tests | passed, with skips | 3 | 2 | 0 | 1 | 2.5 s |", done.stdout)
        self.assertIn("| unit | Lab.Accounts.Tests | passed | 1 | 1 | 0 | 0 | 2.5 s |", done.stdout)

    def test_a_failed_test_is_listed_with_the_first_line_of_its_message_and_the_script_still_exits_0(self):
        suite = self.folder("ledger")
        self.trx(suite, "ledger.trx", "Lab.Ledger.IntegrationTests", ["Passed", "Failed"], {1: "Expected 0 | got 5\nat Ledger.cs:12"})

        done = run("ci-test-summary.py", "Integration", str(suite))

        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("| ledger | Lab.Ledger.IntegrationTests | failed | 2 | 1 | 1 | 0 |", done.stdout)
        self.assertIn("| ledger | `Lab.Ledger.IntegrationTests.T1` | Expected 0 / got 5 |", done.stdout)
        self.assertNotIn("Ledger.cs:12", done.stdout)

    def test_each_skipped_test_is_named_unless_the_job_asks_for_the_count(self):
        suite = self.folder("messaging")
        self.trx(suite, "messaging.trx", "Lab.Messaging.IntegrationTests", ["Passed", "NotExecuted", "NotExecuted"])

        named = run("ci-test-summary.py", "Integration", str(suite))
        counted = run("ci-test-summary.py", "--skips", "count", "Unit", str(suite))

        self.assertIn("- messaging: `Lab.Messaging.IntegrationTests.T1`", named.stdout)
        self.assertIn("- messaging: `Lab.Messaging.IntegrationTests.T2`", named.stdout)
        self.assertNotIn("`Lab.Messaging.IntegrationTests.T1`", counted.stdout)
        self.assertIn("2 tests skipped themselves.", counted.stdout)

    def test_coverage_is_the_union_of_every_report_of_the_suite(self):
        suite = self.folder("unit")
        self.trx(suite, "a.trx", "Lab.Ledger.Tests", ["Passed"])
        self.cobertura(suite, "first", [(1, 1, None), (2, 0, None), (3, 1, "1/2"), (4, 0, None)])
        self.cobertura(suite, "second", [(1, 0, None), (2, 3, None), (3, 1, "2/2"), (4, 0, None)])
        self.cobertura(suite, "run/In/host", [(1, 1, None), (2, 0, None), (3, 1, "1/2"), (4, 0, None)])

        done = run("ci-test-summary.py", "Unit", str(suite))

        self.assertIn("| unit | Lab.Ledger | 75.0% | 3 of 4 | 100.0% |", done.stdout)

    def test_one_file_under_different_source_roots_is_counted_once(self):
        suite = self.folder("unit")
        self.trx(suite, "a.trx", "Lab.Ledger.Tests", ["Passed"])
        self.cobertura(suite, "first", [(1, 1, None), (2, 0, None), (3, 1, "1/2")], "/w/lab/", "src/Services/Ledger/Lab.Ledger/C.cs")
        self.cobertura(suite, "second", [(1, 0, None), (2, 1, None), (3, 1, "2/2")], "/w/lab/src/", "Services/Ledger/Lab.Ledger/C.cs")
        self.cobertura(suite, "third", [(1, 0, None), (2, 0, None), (3, 0, "0/2")], "/w/lab/src/Services/", "Ledger/Lab.Ledger/C.cs")

        done = run("ci-test-summary.py", "Unit", str(suite))

        self.assertIn("| unit | Lab.Ledger | 100.0% | 3 of 3 | 100.0% |", done.stdout)

    def test_the_same_name_under_different_source_roots_is_two_files(self):
        suite = self.folder("unit")
        self.trx(suite, "a.trx", "Lab.Ledger.Tests", ["Passed"])
        self.cobertura(suite, "first", [(1, 1, None), (2, 1, None)], "/w/lab/src/Services/Ledger/", "C.cs")
        self.cobertura(suite, "second", [(1, 0, None), (2, 0, None)], "/w/lab/src/Services/Accounts/", "C.cs")

        done = run("ci-test-summary.py", "Unit", str(suite))

        self.assertIn("| unit | Lab.Ledger | 50.0% | 2 of 4 | n/a |", done.stdout)

    def test_a_report_with_several_roots_takes_the_root_under_which_the_file_exists(self):
        suite = self.folder("unit")
        tree = self.folder("tree")
        (tree / "b" / "Ledger").mkdir(parents=True)
        (tree / "b" / "Ledger" / "C.cs").write_text("", encoding="utf-8")
        self.trx(suite, "a.trx", "Lab.Ledger.Tests", ["Passed"])
        self.cobertura(suite, "first", [(1, 1, None), (2, 0, None)], f"{tree}/b/", "Ledger/C.cs")
        several = f"{tree}/a/</source><source>{tree}/b/"
        self.cobertura(suite, "second", [(1, 0, None), (2, 1, None)], several, "Ledger/C.cs")

        done = run("ci-test-summary.py", "Unit", str(suite))

        self.assertIn("| unit | Lab.Ledger | 100.0% | 2 of 2 | n/a |", done.stdout)

    def test_generated_code_under_obj_is_left_out_of_the_coverage(self):
        suite = self.folder("unit")
        self.trx(suite, "a.trx", "Lab.Ledger.Tests", ["Passed"])
        generator = ('<class name="G" filename="src/Lab.Ledger/obj/Debug/net9.0/Gen/RegexGenerator.g.cs"><lines>'
                     '<line number="1" hits="0" branch="False" /><line number="2" hits="0" branch="False" /></lines></class>')
        self.cobertura(suite, "first", [(1, 1, None), (2, 0, None)], "/w/lab/", "src/Lab.Ledger/Ledger.cs", generator)

        done = run("ci-test-summary.py", "Unit", str(suite))

        self.assertIn("| unit | Lab.Ledger | 50.0% | 1 of 2 | n/a |", done.stdout)

    def test_a_folder_without_results_says_so_instead_of_disappearing(self):
        suite = self.folder("bff")

        done = run("ci-test-summary.py", "Integration", str(suite), str(suite.parent / "missing"))

        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("| bff | | no results |", done.stdout)
        self.assertIn("| missing | | no results |", done.stdout)
        self.assertIn("No coverage report was found.", done.stdout)

    def test_an_unreadable_file_is_left_out_without_failing_the_job(self):
        suite = self.folder("unit")
        (suite / "broken.trx").write_text("<TestRun", encoding="utf-8")
        self.trx(suite, "good.trx", "Lab.Ledger.Tests", ["Passed"])

        done = run("ci-test-summary.py", "Unit", str(suite))

        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("| unit | Lab.Ledger.Tests | passed | 1 |", done.stdout)

    def test_wrong_arguments_are_a_usage_error(self):
        for arguments in ((), ("Only a title",), ("--skips", "all", "Unit", "x")):
            with self.subTest(arguments=arguments):
                self.assertEqual(run("ci-test-summary.py", *arguments).returncode, 2)


class Repository(unittest.TestCase):
    """A throwaway git repository the scripts see as the top level, because each of them asks git where the root is."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.repo = pathlib.Path(folder.name).resolve()
        git(self.repo, "init", "-q")


class WorkflowLint(Repository):
    WORKFLOW = "name: sample\non: push\njobs:\n  one:\n    runs-on: ubuntu-latest\n    steps:\n      - run: {command}\n"
    ACTION = "name: sample\ndescription: sample\nruns:\n  using: composite\n  steps:\n    - shell: bash\n      run: |\n        {command}\n"

    def lint(self, workflow="echo ok", action="echo ok"):
        write(self.repo, ".github/workflows/sample.yml", self.WORKFLOW.replace("{command}", workflow))
        write(self.repo, ".github/actions/sample/action.yml", self.ACTION.replace("{command}", action))
        return run("actionlint.sh", cwd=self.repo)

    def test_clean_workflows_and_actions_pass(self):
        done = self.lint()

        self.assertEqual(done.returncode, 0, done.stdout + done.stderr)
        self.assertIn("1 composite action scripts pass shellcheck", done.stdout)

    def test_a_shell_mistake_in_a_workflow_fails(self):
        done = self.lint(workflow="export NOW=\"$(date)\"")

        self.assertEqual(done.returncode, 1)
        self.assertIn("SC2155", done.stdout)

    def test_an_unknown_expression_in_a_workflow_fails(self):
        done = self.lint(workflow="echo ${{ github.nothing }}")

        self.assertEqual(done.returncode, 1)
        self.assertIn("sample.yml", done.stdout)

    def test_a_shell_mistake_in_a_composite_action_fails_with_the_line_of_the_action_file(self):
        done = self.lint(action="rm -rf $TARGET/")

        self.assertEqual(done.returncode, 1)
        self.assertIn("SC2086", done.stdout)
        self.assertIn(".github/actions/sample/action.yml.1.sh line 8", done.stdout)

    def test_an_expression_inside_a_composite_action_script_fails(self):
        done = self.lint(action="echo \"${{ inputs.name }}\"")

        self.assertEqual(done.returncode, 1)
        self.assertIn(".github/actions/sample/action.yml:8: the script interpolates an expression", done.stderr)

    def test_a_checkout_only_its_owner_can_read_is_still_linted(self):
        """The image runs as its own user, which cannot enter a folder with mode 0700 on Linux, so the lint has to run as whoever called it."""
        os.chmod(self.repo, 0o700)

        clean = self.lint()
        broken = self.lint(workflow="export NOW=\"$(date)\"")

        self.assertEqual(clean.returncode, 0, clean.stdout + clean.stderr)
        self.assertEqual(broken.returncode, 1, broken.stdout + broken.stderr)
        self.assertIn("SC2155", broken.stdout)

    def test_each_container_runs_as_the_caller_without_network_and_reads_only(self):
        write(self.repo, ".github/workflows/sample.yml", self.WORKFLOW.replace("{command}", "echo ok"))
        write(self.repo, ".github/actions/sample/action.yml", self.ACTION.replace("{command}", "echo ok"))
        stub = self.repo / "stub"
        calls = self.repo / "calls"
        write(self.repo, "stub/docker", "#!/bin/sh\nprintf '%s\\n' \"$*\" >> \"$DOCKER_CALLS\"\n")
        os.chmod(stub / "docker", 0o755)

        done = run("actionlint.sh", cwd=self.repo, env=dict(os.environ, PATH=f"{stub}{os.pathsep}{os.environ['PATH']}", DOCKER_CALLS=str(calls)))

        self.assertEqual(done.returncode, 0, done.stdout + done.stderr)
        lines = calls.read_text(encoding="utf-8").splitlines()
        self.assertEqual(len(lines), 2)
        for line in lines:
            with self.subTest(call=line):
                self.assertIn(f"--user {os.getuid()}:{os.getgid()} ", line)
                self.assertIn("--network none ", line)
                self.assertRegex(line, r"-v \S+:ro ")


class ComposeFiles(Repository):
    SERVICE = "services:\n  app:\n    image: busybox:1\n    environment:\n      VALUE: {value}\n"

    def check(self, lab="${LAB_VALUE:-default}", vps="${VPS_VALUE:-default}", example="DECLARED=\n"):
        write(self.repo, "infra/docker-compose.yml", self.SERVICE.replace("{value}", lab))
        write(self.repo, "deploy/vps/docker-compose.yml", self.SERVICE.replace("{value}", vps))
        write(self.repo, ".env.example", example)
        return run("compose-check.sh", cwd=self.repo, env={"PATH": os.environ["PATH"], "HOME": os.environ.get("HOME", "")})

    def test_two_files_that_resolve_pass(self):
        done = self.check()

        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertIn("infra/docker-compose.yml resolves", done.stdout)
        self.assertIn("deploy/vps/docker-compose.yml resolves", done.stdout)

    def test_a_required_variable_does_not_need_a_real_value(self):
        done = self.check(lab="${AUTH_SIGNING_KEY:?set it in .env}", vps="${POSTGRES_PASSWORD?the deploy writes it}")

        self.assertEqual(done.returncode, 0, done.stderr)

    def test_a_variable_declared_in_the_example_env_file_passes(self):
        done = self.check(lab="${DECLARED}")

        self.assertEqual(done.returncode, 0, done.stderr)

    def test_a_variable_with_no_default_and_no_declaration_fails(self):
        for file, arguments in (("infra/docker-compose.yml", {"lab": "${TYPO_IN_NAME}"}), ("deploy/vps/docker-compose.yml", {"vps": "${TYPO_IN_NAME}"})):
            with self.subTest(file=file):
                done = self.check(**arguments)

                self.assertEqual(done.returncode, 1)
                self.assertIn("TYPO_IN_NAME", done.stderr)
                self.assertIn(f"compose-check: {file} reads a variable that has no default", done.stderr)

    def test_a_file_that_is_not_valid_compose_fails(self):
        for file, arguments in (("infra/docker-compose.yml", {"lab": "ok\n    ports: not-a-list"}), ("deploy/vps/docker-compose.yml", {"vps": "ok\n    ports: not-a-list"})):
            with self.subTest(file=file):
                done = self.check(**arguments)

                self.assertEqual(done.returncode, 1)
                self.assertIn(f"compose-check: {file} does not resolve", done.stderr)


class DocsFingerprints(unittest.TestCase):
    """Runs the check in a copy of the repository as committed, so the real pages, sources and lock are what is compared."""

    SOURCE = "AGENTS.md"
    LOCK = "docs-public/sources.lock.json"

    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.TemporaryDirectory()
        cls.repo = pathlib.Path(cls.folder.name).resolve()
        subprocess.run(["git", "checkout-index", "--all", f"--prefix={cls.repo}/"], cwd=ROOT, check=True)
        git(cls.repo, "init", "-q")
        git(cls.repo, "add", "--all")
        git(cls.repo, "commit", "-q", "-m", "copy")

    @classmethod
    def tearDownClass(cls):
        cls.folder.cleanup()

    def setUp(self):
        git(self.repo, "reset", "-q", "--hard")
        git(self.repo, "clean", "-q", "-fdx")

    def check(self, *arguments, env=None):
        return run("docs-check.sh", *arguments, cwd=self.repo, env=env)

    def edit_source(self):
        with open(self.repo / self.SOURCE, "a", encoding="utf-8") as source:
            source.write("\nOne more rule.\n")

    def acknowledge(self):
        subprocess.run(["node", "docs-public/build/sources.mjs", "ack"], cwd=self.repo, capture_output=True, check=True)

    def test_the_committed_repository_passes_both_ways(self):
        for arguments in ((), ("--staged",)):
            with self.subTest(arguments=arguments):
                done = self.check(*arguments)

                self.assertEqual(done.returncode, 0, done.stderr)
                self.assertIn("every source matches sources.lock.json", done.stdout)

    def test_a_changed_source_fails_and_names_the_page_and_the_source(self):
        self.edit_source()

        done = self.check()

        self.assertEqual(done.returncode, 1)
        self.assertIn("change-policy", done.stderr)
        self.assertIn(f"changed: {self.SOURCE}", done.stderr)
        self.assertIn("make docs-public-ack", done.stderr)

    def test_the_staged_check_reads_the_index_and_not_the_working_tree(self):
        self.edit_source()

        self.assertEqual(self.check("--staged").returncode, 0)

        git(self.repo, "add", self.SOURCE)
        staged = self.check("--staged")

        self.assertEqual(staged.returncode, 1)
        self.assertIn(f"changed: {self.SOURCE}", staged.stderr)
        self.assertIn("this is the staged content", staged.stderr)

    def test_acknowledging_passes_only_once_the_lock_is_staged_with_the_source(self):
        self.edit_source()
        git(self.repo, "add", self.SOURCE)
        self.acknowledge()

        self.assertEqual(self.check().returncode, 0)
        self.assertEqual(self.check("--staged").returncode, 1)

        git(self.repo, "add", self.LOCK)

        self.assertEqual(self.check("--staged").returncode, 0)

    def test_a_lock_staged_without_its_source_fails_the_staged_check(self):
        self.edit_source()
        self.acknowledge()
        git(self.repo, "add", self.LOCK)

        staged = self.check("--staged")

        self.assertEqual(staged.returncode, 1)
        self.assertIn(f"changed: {self.SOURCE}", staged.stderr)

    def test_the_staged_check_follows_the_index_git_hands_to_a_hook(self):
        self.edit_source()
        git(self.repo, "add", self.SOURCE)
        git(self.repo, "config", "core.hooksPath", "hooks")
        write(self.repo, "hooks/pre-commit", f"#!/usr/bin/env bash\nexec bash {SCRIPTS / 'docs-check.sh'} --staged\n")
        os.chmod(self.repo / "hooks" / "pre-commit", 0o755)
        identity = ["-c", "user.name=guards", "-c", "user.email=guards@example.invalid", "-c", "commit.gpgsign=false"]

        def commit(message, *paths):
            return subprocess.run(["git", *identity, "commit", "-q", "-m", message, *paths], cwd=self.repo, capture_output=True, text=True, check=False)

        refused = commit("source without its page")
        self.acknowledge()
        git(self.repo, "add", self.LOCK)
        accepted = commit("source with its page")
        self.edit_source()
        self.acknowledge()
        by_path = commit("the same again, committed by path", self.SOURCE, self.LOCK)

        self.assertEqual(refused.returncode, 1, refused.stderr)
        self.assertIn(f"changed: {self.SOURCE}", refused.stderr)
        self.assertEqual(accepted.returncode, 0, accepted.stderr)
        self.assertEqual(by_path.returncode, 0, by_path.stderr)

    def test_the_relative_index_path_of_a_plain_commit_still_reads_the_index(self):
        """Git hands a plain commit `.git/index`. Read from the snapshot folder that path finds nothing, and a tracked file under an ignored name drops out of the hash."""
        lock = json.loads((self.repo / self.LOCK).read_text(encoding="utf-8"))
        folder = next(source for unit in lock["units"].values() for source in unit["sources"] if (self.repo / source).is_dir())
        write(self.repo, f"{folder}/bin/kept.txt", "tracked on purpose\n")
        git(self.repo, "add", "--force", f"{folder}/bin/kept.txt")
        self.acknowledge()
        git(self.repo, "add", self.LOCK)

        done = self.check("--staged", env={**os.environ, "GIT_INDEX_FILE": ".git/index"})

        self.assertEqual(done.returncode, 0, done.stderr)

    def test_without_node_the_check_fails_instead_of_passing_unseen(self):
        with tempfile.TemporaryDirectory() as tools:
            os.symlink(shutil.which("git"), pathlib.Path(tools) / "git")

            done = self.check(env={"PATH": tools})

        self.assertEqual(done.returncode, 1)
        self.assertIn("docs-check: node is not installed", done.stderr)

    def test_an_unknown_argument_is_a_usage_error(self):
        done = self.check("--all")

        self.assertEqual(done.returncode, 2)
        self.assertIn("usage: docs-check.sh [--staged]", done.stderr)


if __name__ == "__main__":
    unittest.main(verbosity=2)
