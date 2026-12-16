import copy
import importlib.util
import pathlib
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("vps_compose_policy", ROOT / "scripts" / "vps-compose-policy.py")
policy = importlib.util.module_from_spec(spec)
spec.loader.exec_module(policy)


class VpsComposePolicyTests(unittest.TestCase):
    def setUp(self):
        self.document = policy.load()

    def mutated(self, service, change):
        document = copy.deepcopy(self.document)
        change(document["services"][service])
        return policy.problems_of(document)

    def assertCaught(self, service, change, fragment):
        problems = self.mutated(service, change)
        self.assertTrue(any(p.startswith(f"{service}:") and fragment in p for p in problems), problems)

    def test_the_committed_compose_file_passes(self):
        self.assertEqual(policy.problems_of(self.document), [])

    def test_every_service_of_the_demo_is_checked(self):
        expected = {"eventstore", "mongo", "postgres", "redis", "mailpit", "accounts-api", "identity", "transfers", "ledger-migrate", "bff", "docs", "study", "edge"}
        self.assertEqual(set(self.document["services"]), expected)

    def test_a_writable_root_filesystem_is_refused(self):
        self.assertCaught("postgres", lambda s: s.pop("read_only"), "read_only")
        self.assertCaught("identity", lambda s: s.update(read_only=False), "read_only")

    def test_capabilities_must_all_be_dropped(self):
        self.assertCaught("mongo", lambda s: s.pop("cap_drop"), "cap_drop")
        self.assertCaught("redis", lambda s: s.update(cap_drop=["NET_RAW"]), "cap_drop")

    def test_only_net_bind_service_may_come_back(self):
        self.assertCaught("edge", lambda s: s.update(cap_add=["NET_BIND_SERVICE", "SYS_ADMIN"]), "SYS_ADMIN")

    def test_no_new_privileges_is_required(self):
        self.assertCaught("bff", lambda s: s.pop("security_opt"), "no-new-privileges")
        self.assertCaught("eventstore", lambda s: s.update(security_opt=["no-new-privileges:false"]), "no-new-privileges")

    def test_process_and_memory_limits_are_required(self):
        self.assertCaught("transfers", lambda s: s.pop("pids_limit"), "pids_limit")
        self.assertCaught("mailpit", lambda s: s.update(pids_limit=-1), "pids_limit")
        self.assertCaught("docs", lambda s: s.pop("mem_limit"), "mem_limit")

    def test_root_or_a_missing_user_is_refused(self):
        self.assertCaught("study", lambda s: s.pop("user"), "user")
        self.assertCaught("mongo", lambda s: s.update(user="root"), "user")
        self.assertCaught("postgres", lambda s: s.update(user="0:0"), "user")

    def test_a_third_party_image_by_tag_is_refused(self):
        self.assertCaught("redis", lambda s: s.update(image="redis:7-alpine"), "not pinned by digest")
        self.assertCaught("edge", lambda s: s.update(image="caddy@sha256:short"), "not pinned by digest")

    def test_an_image_built_here_must_come_from_the_pinned_variable(self):
        self.assertCaught("accounts-api", lambda s: s.update(image="lab/accounts:latest"), "LAB_IMAGE_")

    def test_privileged_host_namespaces_and_the_docker_socket_are_refused(self):
        self.assertCaught("mailpit", lambda s: s.update(privileged=True), "privileged")
        self.assertCaught("redis", lambda s: s.update(network_mode="host"), "host namespaces")
        self.assertCaught("edge", lambda s: s["volumes"].append("/var/run/docker.sock:/var/run/docker.sock"), "Docker socket")

    def test_every_host_namespace_is_refused(self):
        for key in ("pid", "ipc", "uts", "userns_mode", "cgroup"):
            with self.subTest(key=key):
                self.assertCaught("mongo", lambda s, k=key: s.update({k: "host"}), key)

    def test_turning_off_seccomp_apparmor_or_selinux_is_refused(self):
        for option in ("seccomp:unconfined", "seccomp=unconfined", "apparmor:unconfined", "label=disable"):
            with self.subTest(option=option):
                self.assertCaught("bff", lambda s, o=option: s["security_opt"].append(o), "confinement")

    def test_mounting_the_host_root_or_a_system_path_is_refused(self):
        for source in ("/", "/etc", "/proc/sys", "/var/lib/docker/volumes", "/run/containerd"):
            with self.subTest(source=source):
                self.assertCaught("edge", lambda s, v=source: s["volumes"].append(f"{v}:/host:ro"), "host path")
        self.assertCaught("postgres", lambda s: s["volumes"].append({"type": "bind", "source": "/", "target": "/host"}), "host path")

    def test_the_demo_bind_mounts_stay_allowed(self):
        self.assertFalse(policy.host_path("/srv/lab/web"))
        self.assertFalse(policy.host_path("/etcetera"))
        self.assertFalse(policy.host_path("/runner/work"))


if __name__ == "__main__":
    unittest.main()
