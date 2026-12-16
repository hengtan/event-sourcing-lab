#!/usr/bin/env python3
"""Fails when a service of the VPS compose file runs without the hardening the demo relies on.

Every service must run with a read-only root filesystem, every Linux capability dropped (only NET_BIND_SERVICE may come back, for the
Caddy binary that carries it as a file capability), no-new-privileges, a process limit, a memory limit and an explicit user that is not
root. A third-party image is pinned by digest, so a tag moved upstream never reaches the server unseen. An image this repository builds
comes from a LAB_IMAGE_* variable, which the deploy fills with the digest CI tested (scripts/vps/lib.sh refuses anything else).
"""
import pathlib
import re
import sys

import yaml

ROOT = pathlib.Path(__file__).resolve().parent.parent
COMPOSE = ROOT / "deploy" / "vps" / "docker-compose.yml"
ALLOWED_CAP_ADD = {"NET_BIND_SERVICE"}
PINNED = re.compile(r"^[a-z0-9][a-z0-9._/-]*(:[A-Za-z0-9._-]+)?@sha256:[0-9a-f]{64}$")
FIRST_PARTY = re.compile(r"^\$\{LAB_IMAGE_[A-Z]+:-lab/[a-z]+:local\}$")
ROOT_USERS = {"", "0", "root"}
HOST_NAMESPACES = ("network_mode", "pid", "ipc", "uts", "userns_mode", "cgroup")
UNCONFINED = re.compile(r"^(seccomp|apparmor)[:=]unconfined$|^label[:=]disable$")
HOST_PATHS = ("/proc", "/sys", "/dev", "/etc", "/boot", "/root", "/var/lib/docker", "/run", "/var/run")


def is_root(user):
    name = str(user).split(":", 1)[0].strip()
    return name in ROOT_USERS


def host_path(source):
    path = "/" + source.strip("/")
    return path == "/" or any(path == p or path.startswith(p + "/") for p in HOST_PATHS)


def service_problems(name, service):
    problems = []

    def fail(message):
        problems.append(f"{name}: {message}")

    if service.get("read_only") is not True:
        fail("read_only: true is missing (writable paths go in tmpfs or a volume)")
    if [str(c).upper() for c in service.get("cap_drop") or []] != ["ALL"]:
        fail("cap_drop must be [ALL]")
    extra = {str(c).upper() for c in service.get("cap_add") or []} - ALLOWED_CAP_ADD
    if extra:
        fail(f"cap_add brings back {sorted(extra)}, only {sorted(ALLOWED_CAP_ADD)} is allowed")
    if "no-new-privileges:true" not in [str(o).replace("=", ":") for o in service.get("security_opt") or []]:
        fail("security_opt must contain no-new-privileges:true")
    pids = service.get("pids_limit")
    if not isinstance(pids, int) or isinstance(pids, bool) or pids <= 0:
        fail("pids_limit must be a positive number")
    if not service.get("mem_limit"):
        fail("mem_limit is missing")
    if "user" not in service or is_root(service["user"]):
        fail("user must be set and must not be root")
    if service.get("privileged"):
        fail("privileged is not allowed")
    shared = [key for key in HOST_NAMESPACES if str(service.get(key, "")) == "host"]
    if shared:
        fail(f"host namespaces are not allowed ({', '.join(shared)})")
    for option in service.get("security_opt") or []:
        if UNCONFINED.match(str(option).strip()):
            fail(f"security_opt {option!r} turns off a kernel confinement")
    for volume in service.get("volumes") or []:
        source = volume.get("source", "") if isinstance(volume, dict) else str(volume).split(":", 1)[0]
        if "docker.sock" in source:
            fail("the Docker socket must not be mounted")
        elif source.startswith("/") and host_path(source):
            fail(f"the host path {source!r} must not be mounted")
    image = str(service.get("image", ""))
    if "build" in service:
        if not FIRST_PARTY.match(image):
            fail(f"an image built here must come from a LAB_IMAGE_* variable the deploy pins by digest, got {image!r}")
    elif not PINNED.match(image):
        fail(f"third-party image {image!r} is not pinned by digest (name:tag@sha256:...)")
    return problems


def problems_of(document):
    services = (document or {}).get("services") or {}
    if not services:
        return ["the compose file has no services"]
    found = []
    for name, service in services.items():
        found += service_problems(name, service or {})
    return found


def load(path=COMPOSE):
    with open(path) as f:
        return yaml.safe_load(f)


def main(argv):
    path = pathlib.Path(argv[1]) if len(argv) > 1 else COMPOSE
    document = load(path)
    found = problems_of(document)
    for problem in found:
        print(f"FAIL {problem}", file=sys.stderr)
    if found:
        print(f"{len(found)} hardening problem(s) in {path}", file=sys.stderr)
        return 1
    print(f"{len(document['services'])} services in {path.relative_to(ROOT) if path.is_relative_to(ROOT) else path} are hardened and pinned")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
