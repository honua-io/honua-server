#!/usr/bin/env python3
"""Check every documented honua-migrate command against the CLI release the guides pin.

Each guide under docs/guides/migrate names the CLI version it was written for. This installs
that release into a throwaway virtual environment, then runs `--help` for every subcommand a
guide uses and confirms each `--option` it passes is one that subcommand accepts.

A fenced block preceded by `<!-- migrate-cli: unreleased -->` documents options the pinned
release does not have yet and is skipped.

    python3 scripts/docs-validation/migrate_cli_commands.py
"""
from __future__ import annotations

import os
import re
import subprocess
import sys
import tempfile
import venv
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
GUIDES = REPO_ROOT / "docs/guides/migrate"
WHEEL_URL = ("https://github.com/honua-io/honua-migrate/releases/download/"
             "honua-migrate-v{version}/honua_migrate-{version}-py3-none-any.whl")
PIN = re.compile(r"honua-migrate/releases/download/honua-migrate-v(?P<version>[0-9][0-9A-Za-z.\-]*)/")
FENCE = re.compile(r"(?P<marker><!-- migrate-cli: unreleased -->\s*)?```[a-z]*\n(?P<body>.*?)```", re.S)
INLINE = re.compile(r"`(honua-migrate [^`]+)`")
OPTION = re.compile(r"(?<![\w-])(--[a-z][a-z0-9-]*)")
SUBCOMMAND = re.compile(r"^[a-z][a-z-]*$")


@dataclass(frozen=True)
class DocumentedCommand:
    source: str
    path: tuple[str, ...]
    options: tuple[str, ...]


def pinned_versions(texts: dict[str, str]) -> set[str]:
    return {match["version"] for text in texts.values() for match in PIN.finditer(text)}


def command_lines(text: str) -> list[str]:
    lines: list[str] = []
    for fence in FENCE.finditer(text):
        if fence["marker"]:
            continue
        joined = re.sub(r"\\\n\s*", " ", fence["body"])
        lines.extend(line.strip() for line in joined.splitlines() if line.strip().startswith("honua-migrate "))
    lines.extend(match.group(1) for match in INLINE.finditer(text))
    return lines


def parse_command(source: str, line: str) -> DocumentedCommand:
    tokens = line.split()[1:]
    path: list[str] = []
    for token in tokens:
        if not SUBCOMMAND.match(token):
            break
        path.append(token)
    options = tuple(dict.fromkeys(OPTION.findall(line)))
    return DocumentedCommand(source, tuple(path), options)


def documented_commands(texts: dict[str, str]) -> list[DocumentedCommand]:
    return [parse_command(source, line) for source, text in texts.items() for line in command_lines(text)]


def problems_for(command: DocumentedCommand, help_text: str | None) -> list[str]:
    name = " ".join(("honua-migrate", *command.path))
    if help_text is None:
        return [f"{command.source}: `{name}` is not a command in the pinned CLI"]
    return [f"{command.source}: `{name}` has no option {option}"
            for option in command.options if option != "--help" and not _lists_option(help_text, option)]


def _lists_option(help_text: str, option: str) -> bool:
    return re.search(rf"(?<![\w-]){re.escape(option)}(?![\w-])", help_text) is not None


def install_cli(version: str, directory: Path) -> Path:
    venv.create(directory, with_pip=True)
    python = directory / "bin" / "python"
    subprocess.run([str(python), "-m", "pip", "install", "--quiet", WHEEL_URL.format(version=version)], check=True)
    return directory / "bin" / "honua-migrate"


TERMINAL_FORCING_VARIABLES = ("GITHUB_ACTIONS", "FORCE_COLOR", "PY_COLORS", "TTY_COMPATIBLE")


def plain_help_environment() -> dict[str, str]:
    """Typer forces styled output on CI runners, which splits option names with escape codes."""
    environment = {name: value for name, value in os.environ.items() if name not in TERMINAL_FORCING_VARIABLES}
    return {**environment, "COLUMNS": "200", "NO_COLOR": "1"}


def read_help(cli: Path, path: tuple[str, ...]) -> str | None:
    result = subprocess.run([str(cli), *path, "--help"], capture_output=True, text=True, check=False,
                            env=plain_help_environment())
    return result.stdout if result.returncode == 0 else None


def main() -> int:
    texts = {str(page.relative_to(REPO_ROOT)): page.read_text(encoding="utf-8") for page in sorted(GUIDES.glob("*.md"))}
    versions = pinned_versions(texts)
    if len(versions) != 1:
        print(f"The migration guides must pin exactly one honua-migrate release; found {sorted(versions) or 'none'}.")
        return 1

    commands = documented_commands(texts)
    with tempfile.TemporaryDirectory() as directory:
        cli = install_cli(versions.pop(), Path(directory))
        helps = {path: read_help(cli, path) for path in {command.path for command in commands}}
        problems = [problem for command in commands for problem in problems_for(command, helps[command.path])]

    for problem in problems:
        print(problem)
    print(f"Checked {len(commands)} documented honua-migrate commands: {len(problems)} problem(s).")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
