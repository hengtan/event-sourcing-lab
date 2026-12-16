#!/usr/bin/env python3
"""Writes every `run:` script of the composite actions to a directory, so shellcheck can read them.

actionlint runs shellcheck over the `run:` blocks of the workflows, but it does not open a composite action, and the lab-stack action
holds the shell every stack job depends on. Each script is written under the path of its action, padded with empty lines so that a line
number shellcheck reports is the line in action.yml. A script that interpolates `${{ }}` is refused: the value would be pasted into the
shell text before bash parses it, so it has to arrive through `env:` instead. Only bash steps are understood.
"""
import pathlib
import re
import sys

RUN = re.compile(r"^(\s*)(- )?run:\s*(.*)$")


def indent(line):
    return len(line) - len(line.lstrip(" "))


def scripts(text):
    """Each `run:` script as (first line of the script, in the file's own numbering, and its lines)."""
    lines = text.splitlines()
    index = 0
    while index < len(lines):
        match = RUN.match(lines[index])
        index += 1
        if not match:
            continue
        key = len(match.group(1)) + (2 if match.group(2) else 0)
        value = match.group(3).strip()
        if not re.fullmatch(r"\|[-+]?", value):
            if not value or value[0] in ">|":
                raise ValueError(f"line {index}: write the script as a literal block (`run: |`) or on one line")
            yield index, [value]
            continue
        start = index
        while index < len(lines) and (not lines[index].strip() or indent(lines[index]) > key):
            index += 1
        body = lines[start:index]
        margin = min((indent(line) for line in body if line.strip()), default=0)
        yield start + 1, [line[margin:] for line in body]


def problems(path, text):
    found = [f"{path}: `shell: {shell}` is not bash, and only bash steps are checked" for shell in re.findall(r"\n\s+(?:- )?shell: (\S+)", text) if shell != "bash"]
    for first, body in scripts(text):
        for offset, line in enumerate(body):
            if "${{" in line:
                found.append(f"{path}:{first + offset}: the script interpolates an expression; pass the value through env: and read \"$NAME\"")
    return found


def main():
    if len(sys.argv) != 3:
        print("usage: action-scripts.py <repository root> <output directory>", file=sys.stderr)
        return 2
    root, out = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
    failures = []
    for action in sorted((root / ".github" / "actions").glob("*/action.y*ml")):
        relative = action.relative_to(root).as_posix()
        text = action.read_text(encoding="utf-8")
        failures += problems(relative, text)
        for number, (first, body) in enumerate(scripts(text), start=1):
            target = out / f"{relative}.{number}.sh"
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text("\n" * (first - 1) + "\n".join(body) + "\n", encoding="utf-8")
            print(target.relative_to(out).as_posix())
    for failure in failures:
        print(f"  FAIL {failure}", file=sys.stderr)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
