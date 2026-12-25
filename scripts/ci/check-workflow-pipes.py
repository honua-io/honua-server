#!/usr/bin/env python3
"""Refuse a workflow step that pipes a command without pipefail.

GitHub runs a step without `shell:` as `bash -e`, so the step takes the exit code of the last
command in a pipe and stays green when an earlier one fails. `shell: bash` adds pipefail.

    check-workflow-pipes.py [root]
"""

from pathlib import Path
import re
import sys

import yaml

DEFAULT_SHELL = "bash -e {0}"
PIPEFAIL = re.compile(r"(?:^|;)[ \t]*set[ \t]+-[^\n;|&]*\bpipefail\b", re.MULTILINE)
EXPRESSION = re.compile(r"\$\{\{.*?\}\}", re.DOTALL)
HEREDOC = re.compile(r"<<-?[ \t]*(['\"\\]?)([\w-]+)\1?")
TEST_OR_ARITHMETIC = re.compile(r"\[\[.*?\]\]|\(\(.*?\)\)", re.DOTALL)
CASE_LABEL = re.compile(r"^[ \t]*\(?[^\s()|;]+(?:[ \t]*\|[ \t]*[^\s()|;]+)+\)", re.MULTILINE)


def blank(text):
    return re.sub(r"[^\n]", " ", text)


def without_heredocs(script):
    kept, terminator = [], None
    for line in script.split("\n"):
        if terminator is not None:
            if line.strip() == terminator:
                terminator = None
            kept.append("")
            continue
        kept.append(line)
        code = TEST_OR_ARITHMETIC.sub(lambda match: blank(match[0]), without_quotes_and_comments(line))
        if (match := HEREDOC.search(line)) and "<<<" not in line and code.startswith("<<", match.start()):
            terminator = match[2]
    return "\n".join(kept)


def without_quotes_and_comments(script):
    """Blank quoted text and comments, but keep commands substituted inside double quotes."""
    out, stack, index = [], ["code"], 0
    while index < len(script):
        char, state = script[index], stack[-1]
        if state == "single":
            if char == "'":
                stack.pop()
            out.append("\n" if char == "\n" else " ")
        elif char == "\\" and index + 1 < len(script):
            out.append(" " + ("\n" if script[index + 1] == "\n" else " "))
            index += 1
        elif script.startswith("$(", index):
            stack.append("substitution")
            out.append("$(")
            index += 1
        elif state == "double":
            if char == '"':
                stack.pop()
            out.append("\n" if char == "\n" else " ")
        elif char in "'\"":
            stack.append("single" if char == "'" else "double")
            out.append(" ")
        elif char == "#" and (index == 0 or script[index - 1] in " \t\n;("):
            while index < len(script) and script[index] != "\n":
                index += 1
            continue
        else:
            if char == "(":
                stack.append("group")
            elif char == ")" and len(stack) > 1:
                stack.pop()
            out.append(char)
        index += 1
    return "".join(out)


def first_pipe(script):
    """Return the offset of the first pipe between commands, or None."""
    code = EXPRESSION.sub(lambda match: blank(match[0]).replace(" ", "x"), script)
    code = without_quotes_and_comments(without_heredocs(code))
    code = TEST_OR_ARITHMETIC.sub(lambda match: blank(match[0]), code)
    code = CASE_LABEL.sub(lambda match: blank(match[0]), code)
    match = re.search(r"(?<![|>])\|(?!\|)", code)
    return None if match is None else (code, match.start())


def has_unguarded_pipe(script, shell):
    if shell == "bash" or "pipefail" in shell or Path(shell.split()[0]).name not in ("bash", "sh"):
        return False
    found = first_pipe(script)
    if found is None:
        return False
    code, offset = found
    guard = PIPEFAIL.search(code)
    return guard is None or guard.start() > offset


def default_shell(node):
    return ((node.get("defaults") or {}).get("run") or {}).get("shell")


def step_lists(definition):
    for name, job in (definition.get("jobs") or {}).items():
        windows = "windows" in str(job.get("runs-on", "")).lower()
        shell = default_shell(job) or default_shell(definition) or ("pwsh" if windows else DEFAULT_SHELL)
        yield name, job.get("steps") or [], shell
    if "runs" in definition:
        yield "action", definition["runs"].get("steps") or [], DEFAULT_SHELL


def unguarded_steps(definition):
    for job, steps, shell in step_lists(definition):
        for number, step in enumerate(steps, start=1):
            if "run" in step and has_unguarded_pipe(str(step["run"]), step.get("shell") or shell):
                yield job, step.get("name") or f"step {number}"


def definitions(root):
    github = root / ".github"
    paths = [*github.glob("workflows/*.y*ml"), *github.glob("actions/**/action.y*ml")]
    return sorted(paths)


def main(root):
    failures = [f"{path.relative_to(root)}: {job}: {step}"
                for path in definitions(root)
                for job, step in unguarded_steps(yaml.load(path.read_text(encoding="utf-8"), Loader=yaml.BaseLoader) or {})]
    for failure in failures:
        print(f"::error::{failure}: a pipe hides the exit code of its first command. Add `shell: bash` to the step.")
    print(f"unguarded pipes: {len(failures)}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1] if len(sys.argv) > 1 else Path(__file__).resolve().parents[2])))
