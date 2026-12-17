import json
import os
import pathlib
import shutil
import stat
import subprocess
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
LIB = ROOT / "scripts" / "vps" / "lib.sh"

FAKE_DOCKER = """#!/usr/bin/env bash
set -euo pipefail
case "$1" in
  ps) cat "$FAKE/ids" ;;
  inspect)
    case "$3" in
      *com.docker.compose.service*) cat "$FAKE/$4/name" ;;
      *) cat "$FAKE/$4/host" ;;
    esac ;;
  top) printf 'PID UID\\n'; cat "$FAKE/$2/uids" ;;
  *) echo "unexpected docker $*" >&2; exit 2 ;;
esac
"""

HARDENED = {"readonly": "true", "capdrop": ["ALL"], "capadd": None, "secopt": ["no-new-privileges:true"], "pids": 256, "memory": 268435456, "privileged": "false"}


class VpsLibTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.dir = pathlib.Path(tmp.name)
        self.fake = self.dir / "fake"
        self.fake.mkdir()
        bin_dir = self.dir / "bin"
        bin_dir.mkdir()
        docker = bin_dir / "docker"
        docker.write_text(FAKE_DOCKER)
        docker.chmod(0o755)
        self.env = dict(os.environ, FAKE=str(self.fake), PATH=f"{bin_dir}:{os.environ['PATH']}", LAB_DIR=str(self.dir / "lab"))
        self.containers = []

    def no_containers(self):
        shutil.rmtree(self.fake)
        self.fake.mkdir()
        self.containers = []

    def container(self, name, uids=("1654",), **changes):
        config = dict(HARDENED, **changes)
        cid = f"c{len(self.containers)}"
        folder = self.fake / cid
        folder.mkdir()
        (folder / "name").write_text(f"{name}\n")
        fields = [config["readonly"], json.dumps(config["capdrop"]), json.dumps(config["capadd"]), json.dumps(config["secopt"]), str(config["pids"]), str(config["memory"]), config["privileged"]]
        (folder / "host").write_text(" ".join(fields).replace(", ", ",") + "\n")
        (folder / "uids").write_text("".join(f"{i + 1} {uid}\n" for i, uid in enumerate(uids)))
        self.containers.append(cid)
        (self.fake / "ids").write_text("\n".join(self.containers) + "\n")

    def run_lib(self, function, *args):
        script = f'. "{LIB}"; remote() {{ bash -c "$*"; }}; {function} "$@"'
        return subprocess.run(["bash", "-c", script, "lib", *args], env=self.env, capture_output=True, text=True)

    def test_a_hardened_stack_passes(self):
        self.container("accounts-api")
        self.container("edge", uids=("65534",), capadd=["NET_BIND_SERVICE"])
        result = self.run_lib("hardening_check")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("ok   edge read-only, cap_drop ALL, cap_add NET_BIND_SERVICE", result.stdout)
        self.assertIn("ok   accounts-api read-only, cap_drop ALL, cap_add none", result.stdout)

    def test_a_capability_added_at_runtime_fails(self):
        self.container("edge", uids=("65534",), capadd=["NET_BIND_SERVICE", "SYS_ADMIN"])
        result = self.run_lib("hardening_check")
        self.assertEqual(result.returncode, 1, result.stdout)
        self.assertIn("FAIL edge: cap-add", result.stderr)

    def test_each_missing_flag_fails(self):
        cases = {
            "writable-root": {"readonly": "false"},
            "capabilities": {"capdrop": ["NET_RAW"]},
            "new-privileges": {"secopt": None},
            "no-pids-limit": {"pids": 0},
            "no-memory-limit": {"memory": 0},
            "privileged": {"privileged": "true"},
        }
        for problem, change in cases.items():
            with self.subTest(problem=problem):
                self.no_containers()
                self.container("mongo", uids=("999",), **change)
                result = self.run_lib("hardening_check")
                self.assertEqual(result.returncode, 1, result.stdout)
                self.assertIn(problem, result.stderr)

    def test_a_root_process_fails(self):
        self.container("postgres", uids=("999", "0"))
        result = self.run_lib("hardening_check")
        self.assertEqual(result.returncode, 1, result.stdout)
        self.assertIn("root-process", result.stderr)

    def test_a_service_list_checks_only_those_services_and_requires_each_one(self):
        self.container("mongo", uids=("0",))
        self.container("docs", uids=("65534",), capadd=["NET_BIND_SERVICE"])
        only_docs = self.run_lib("hardening_check", "docs")
        self.assertEqual(only_docs.returncode, 0, only_docs.stderr)
        self.assertNotIn("mongo", only_docs.stdout + only_docs.stderr)
        missing = self.run_lib("hardening_check", "docs", "study")
        self.assertEqual(missing.returncode, 1, missing.stdout)
        self.assertIn("FAIL study: no running container", missing.stderr)

    def test_the_edge_mounts_become_readable_by_the_edge_user(self):
        lab = self.dir / "lab"
        web = lab / "web" / "assets"
        web.mkdir(parents=True)
        page = web / "index.js"
        page.write_text("console.log(1)\n")
        page.chmod(0o600)
        web.chmod(0o700)
        caddyfile = lab / "app" / "deploy" / "vps" / "edge" / "Caddyfile"
        caddyfile.parent.mkdir(parents=True)
        caddyfile.write_text(":80\n")
        caddyfile.chmod(0o600)
        result = self.run_lib("edge_mounts_readable")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(page.stat().st_mode & stat.S_IROTH)
        self.assertTrue(web.stat().st_mode & stat.S_IXOTH)
        self.assertTrue(caddyfile.stat().st_mode & stat.S_IROTH)


if __name__ == "__main__":
    unittest.main()
