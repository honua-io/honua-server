#!/usr/bin/env python3
"""Update the <parsers:profile> element in a CITE test-params.xml file with XML escaping."""

import argparse
import re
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
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("xml_path", type=Path)
    parser.add_argument("profile")
    args = parser.parse_args()
    update_profile(args.xml_path, args.profile)


if __name__ == "__main__":
    main()
