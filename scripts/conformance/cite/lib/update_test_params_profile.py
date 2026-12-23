#!/usr/bin/env python3
"""Update the <parsers:profile> element in a CITE test-params.xml file with XML escaping."""

import re
import sys
from pathlib import Path
from xml.sax.saxutils import escape


def update_profile(path: Path, profile: str) -> None:
    escaped = escape(profile)
    text = path.read_text(encoding="utf-8")
    updated, count = re.subn(
        r"<parsers:profile>.*?</parsers:profile>",
        lambda _: f"<parsers:profile>{escaped}</parsers:profile>",
        text,
        flags=re.DOTALL,
    )
    if count == 0:
        raise SystemExit(f"Missing <parsers:profile> element in {path}")
    path.write_text(updated, encoding="utf-8")


def main() -> None:
    if len(sys.argv) != 3:
        raise SystemExit("Usage: update_test_params_profile.py <test-params.xml> <profile>")
    update_profile(Path(sys.argv[1]), sys.argv[2])


if __name__ == "__main__":
    main()
