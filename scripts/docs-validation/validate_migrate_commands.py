#!/usr/bin/env python3
"""Check every honua-migrate subcommand and option the migration guides use against the CLI they pin."""
from __future__ import annotations

import os
import re
import shlex
import subprocess
import sys
import tempfile
import venv
from pathlib import Path

from install_artifacts import ROOT

GUIDES = ("docs/guides/migrate/from-geoservices-rest.md", "docs/guides/migrate/from-geoserver.md")
PINNED_WHEEL = re.compile(
    r"https://github\.com/honua-io/honua-migrate/releases/download/honua-migrate-v(?P<version>[0-9][\w.]*)"
    r"/honua_migrate-(?P=version)-py3-none-any\.whl")
# A fence that shows options a future CLI release adds; the pinned CLI is not expected to know them.
UNRELEASED = "<!-- migrate-cli:unreleased -->"
FENCE = re.compile(rf"^(?P<marker>{re.escape(UNRELEASED)}\n)?```(?:bash|sh)\n(?P<body>.*?)^```\s*$", re.M | re.S)
ANY_FENCE = re.compile(r"^```.*?^```\s*$", re.M | re.S)
INLINE = re.compile(r"`(honua-migrate [^`]+)`")
RICH_WIDTH_OVERRIDES = ("GITHUB_ACTIONS", "TTY_COMPATIBLE", "TTY_INTERACTIVE", "JUPYTER_COLUMNS")
TRUNCATED = "…"
OPTION = re.compile(r"(?<![\w-])(--[a-z0-9][a-z0-9-]*|-[A-Za-z])(?![\w-])")


def documented_invocations(text: str) -> list[list[str]]:
    """Argument lists after `honua-migrate`, from runnable fences and inline code."""
    invocations = []
    for fence in FENCE.finditer(text):
        if fence["marker"]:
            continue
        for line in fence["body"].replace("\\\n", " ").splitlines():
            tokens = shlex.split(line, comments=True)
            if tokens[:1] == ["honua-migrate"]:
                invocations.append(tokens[1:])
    for span in INLINE.findall(ANY_FENCE.sub("", text)):
        invocations.append(shlex.split(span)[1:])
    return invocations


def subcommands(help_text: str) -> set[str]:
    names, in_commands = set(), False
    for line in help_text.splitlines():
        if "─ Commands " in line:
            in_commands = True
        elif in_commands and line.lstrip().startswith("╰"):
            in_commands = False
        elif in_commands and (match := re.match(r"\s*│\s+([\w-]+)", line)):
            names.add(match[1])
    return names


def resolve_command(tokens: list[str], help_for) -> tuple[tuple[str, ...], list[str], str | None]:
    """Split tokens into the subcommand path and its arguments, or name the subcommand the CLI lacks."""
    path: tuple[str, ...] = ()
    for position, token in enumerate(tokens):
        offered = subcommands(help_for(path))
        if token.startswith("-") or not offered:
            return path, tokens[position:], None
        if token not in offered:
            return path, [], f"no subcommand {token!r} (offers {', '.join(sorted(offered))})"
        path += (token,)
    return path, [], None


def check_invocations(invocations: list[list[str]], help_for) -> list[str]:
    """Problems for subcommands or options the CLI does not offer. help_for(path) returns `--help` text."""
    problems = []
    for tokens in invocations:
        path, arguments, missing = resolve_command(tokens, help_for)
        command = " ".join(("honua-migrate", *path))
        if missing:
            problems.append(f"{command}: {missing}")
            continue
        known = set(OPTION.findall(help_for(path)))
        problems.extend(f"{command}: no option {option}" for option in
                        (argument.split("=", 1)[0] for argument in arguments)
                        if OPTION.fullmatch(option) and option not in known)
    return problems


def pinned_version(texts: dict[str, str]) -> str:
    versions = {match["version"] for text in texts.values() for match in PINNED_WHEEL.finditer(text)}
    if len(versions) != 1:
        raise ValueError(f"The migration guides must pin one honua-migrate release wheel; found {sorted(versions) or 'none'}")
    return versions.pop()


def main() -> int:
    texts = {path: (ROOT / path).read_text(encoding="utf-8") for path in GUIDES}
    version = pinned_version(texts)
    wheel = (f"https://github.com/honua-io/honua-migrate/releases/download/honua-migrate-v{version}"
             f"/honua_migrate-{version}-py3-none-any.whl")
    with tempfile.TemporaryDirectory(prefix="honua-migrate-") as directory:
        environment = Path(directory) / "venv"
        venv.create(environment, with_pip=True)
        subprocess.run([str(environment / "bin/python"), "-m", "pip", "install", "--quiet", wheel],
                       check=True, timeout=300)
        cli = str(environment / "bin/honua-migrate")
        # Rich ignores COLUMNS under GitHub Actions and truncates long option names to fit 80 columns.
        env = {name: value for name, value in os.environ.items() if name not in RICH_WIDTH_OVERRIDES}
        env.update(COLUMNS="200", NO_COLOR="1", TERM="dumb")
        cache: dict[tuple[str, ...], str] = {}

        def help_for(path: tuple[str, ...]) -> str:
            if path not in cache:
                result = subprocess.run([cli, *path, "--help"], env=env, text=True,
                                        capture_output=True, timeout=60)
                if result.returncode:
                    raise RuntimeError(f"honua-migrate {' '.join(path)} --help failed: {result.stderr[-2000:]}")
                if TRUNCATED in result.stdout:
                    raise RuntimeError(f"honua-migrate {' '.join(path)} --help is truncated; widen its terminal")
                cache[path] = result.stdout
            return cache[path]

        problems = [f"{guide}: {problem}" for guide, text in texts.items()
                    for problem in check_invocations(documented_invocations(text), help_for)]
    for problem in problems:
        print(f"::error::{problem}")
    print(f"honua-migrate {version}: {len(cache)} command(s) checked, {len(problems)} problem(s)")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
