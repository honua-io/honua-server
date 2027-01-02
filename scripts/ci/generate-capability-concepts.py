#!/usr/bin/env python3
"""Emit one OKF `capability` concept per entry in the capability registry.

The platform already knows what it can do: `docs/gis/data/capability-keys.v1.json`
names 117 capabilities and `capability-matrix.v1.json` carries each one's
edition, category, maturity split and proving-test count. None of it is reachable
from the documentation bundle, because `docs/gis` is excluded from it — it is
generated evidence feeding a gate, not prose for a reader.

So an agent asking "what can this server do, and where is that documented?" has
to read 135 pages of prose and hope. This closes that: every registry entry
becomes a concept whose `resource` is its stable capability key and which carries
the registry's own facts.

Each page is a pure function of the registry, matrix and manifest crosswalk JSON files. An earlier
draft embedded the pages that discuss each capability, computed by searching the
bundle - which made all 117 concepts depend on the prose of every page, so an
unrelated documentation edit restaled the lot. That view is a report now
(`--report`), not committed output.

This is the "derive the mechanical join, hand-maintain only the judgement" rule
ADR-0058 sets for the capability artifacts, applied to the documentation graph.
The judgement lives in the registry; the concepts are mechanical.

    python3 scripts/ci/generate-capability-concepts.py          # write
    python3 scripts/ci/generate-capability-concepts.py --check  # fail on drift
    python3 scripts/ci/generate-capability-concepts.py --report # prose coverage
"""
from __future__ import annotations

import argparse
import json
import pathlib
import re
import sys

REPO_ROOT = pathlib.Path(__file__).resolve().parents[2]
DATA = REPO_ROOT / "docs" / "gis" / "data"
KEYS_PATH = DATA / "capability-keys.v1.json"
MATRIX_PATH = DATA / "capability-matrix.v1.json"
PROJECTION_PATH = DATA / "capability-projection.v1.json"
CROSSWALK_PATH = DATA / "capability-manifest-crosswalk.v1.json"
REGISTRY_PATH = REPO_ROOT / "src" / "Honua.Core" / "Core" / "Features" / "Capabilities" / "CapabilityRegistry.cs"
OUT_DIR = REPO_ROOT / "docs" / "okf" / "capabilities"
BUNDLE_PATH = REPO_ROOT / "scripts" / "ci" / "okf-bundle.v1.json"

REQUIRES_OPT_IN_EXEMPT_BLOCK = re.compile(
    r"RequiresOptIn\s*=\s*id\s+is\s+not\s*\((?P<body>[^)]+)\)", re.S
)
QUOTED_ID = re.compile(r'"([^"]+)"')

GENERATED = "<!-- GENERATED FILE - DO NOT EDIT. Regenerate with scripts/ci/generate-capability-concepts.py -->"


def load(path: pathlib.Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def bundle_pages() -> list[pathlib.Path]:
    """Every page inside the documentation bundle, so edges only point at it."""
    manifest = load(BUNDLE_PATH)
    root = REPO_ROOT / manifest["root"]
    ex_dirs = {(REPO_ROOT / e["path"]).resolve() for e in manifest.get("excludedDirs", [])}
    ex_files = {(REPO_ROOT / e["path"]).resolve() for e in manifest.get("excludedFiles", [])}
    pages = []
    # Sort on the posix string, not the Path: comparing WindowsPath values is
    # case-insensitive, so the same tree orders differently on Windows and Linux.
    for path in sorted(root.rglob("*.md"), key=lambda p: p.as_posix()):
        resolved = path.resolve()
        if resolved in ex_files or any(p in ex_dirs for p in resolved.parents):
            continue
        if OUT_DIR.resolve() in resolved.parents:
            continue  # do not let generated concepts cite each other
        pages.append(path)
    return pages


def slugify(value: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", value.lower()).strip("-")


def citing_pages(key: str, display_name: str, pages: dict[pathlib.Path, str]) -> list[pathlib.Path]:
    """Pages that name this capability.

    The key is unambiguous; the display name is matched only as a whole phrase,
    so "Admin Control Plane" does not drag in every page that says "admin".
    """
    phrase = re.compile(r"\b" + re.escape(display_name) + r"\b", re.I)
    hits = []
    for path, text in pages.items():
        if key in text or phrase.search(text):
            hits.append(path)
    return hits


# Capabilities with this release posture are never published as customer
# documentation. The registry is the entitlement vocabulary, not a catalogue of
# things a reader may use, and a generated page with a title, an edition and a
# proving-test count reads as an available feature whatever its prose says.
#
# `internal` marks capabilities that support Honua's own hosted operation and are
# not offered to licensees - the Fair Core License prohibits providing Honua to
# third parties as a hosted or managed service, so a licensee can never be the
# party operating them, and there is no GA path to document.
#
# Keyed on status rather than on a list of keys, so a future internal capability
# is excluded by classification instead of by someone remembering to add it here.
UNPUBLISHED_STATUS = {"internal"}
# Statuses that mean "real, but not promised". A capability in one of these
# has no customer page on purpose.
PREVIEW_STATUS = {"preview", "experimental"}
# A capability with no explicit status whose routes are none of them `implemented`
# is shown with its most restrictive surface maturity, so a registry entry that
# never got a status cannot read as GA in the index or on its page.
MATURITY_STATUS_ORDER = ("experimental", "deferred", "preview")
# Statuses whose routes can be off on a default install.
OPT_IN_STATUS = PREVIEW_STATUS | {"deferred"}
SUPPORTED_STATUS = {"ga", "live"}


def _projected_capability(key: str) -> dict | None:
    if not PROJECTION_PATH.exists():
        return None
    for item in load(PROJECTION_PATH).get("capabilities", []):
        if item.get("key") == key:
            return item
    return None


def effective_status(entry: dict, facts: dict) -> str:
    """Return the canonical release maturity from the shared capability projection."""
    canonical = _projected_capability(entry.get("key", ""))
    if canonical and canonical.get("releaseMaturity"):
        return str(canonical["releaseMaturity"]).strip().lower()
    projected = (facts.get("releaseMaturity") or "").strip().lower()
    if projected:
        return projected
    explicit = (facts.get("status") or entry.get("status") or "").lower()
    if explicit:
        return explicit
    maturity = facts.get("maturity") or {}
    if any(maturity.values()) and not maturity.get("implemented"):
        for state in MATURITY_STATUS_ORDER:
            if maturity.get(state):
                return state
        return "preview"
    return "ga"


RESOURCE_DECLARATION = re.compile(r'^resource:\s*"honua://capability/([^"]+)"\s*$', re.M)
# OKF reserves singular `resource` for a page's primary identity, which is one
# value. Most reference pages document several capabilities - the authentication
# guide covers four - so a singular field capped coverage at one capability per
# page and left 74 of 117 concepts with no inbound link at all. `resources:` is a
# producer extension, a YAML list of additional honua://capability/<key> values;
# v0.2 requires consumers to preserve keys they do not know, so it travels safely.
RESOURCES_BLOCK = re.compile(r'^resources:\s*$((?:\n[ \t]+-[^\n]*)+)', re.M)
RESOURCES_ITEM = re.compile(r'-\s*"?honua://capability/([^"\s]+)"?\s*$', re.M)
FRONTMATTER_TITLE = re.compile(r'^title:\s*"?(.+?)"?\s*$', re.M)


def documented_in(root: pathlib.Path) -> dict[str, list[tuple[str, str]]]:
    """Pages that declare a capability in frontmatter, keyed by capability.

    Capability pages were dead ends - a sentence, a table of counts, and no
    outbound link - while the page documenting the capability sat one
    frontmatter field away.

    This reads `resource:` declarations, not prose. That is what keeps the page
    a pure function of its inputs: rewriting a page cannot stale anything here,
    only changing a declared resource can.
    """
    found: dict[str, list[tuple[str, str]]] = {}
    for page in sorted(root.rglob("*.md"), key=lambda q: q.as_posix()):
        rel = page.relative_to(root).as_posix()
        if rel.startswith("okf/capabilities/"):
            continue
        text = page.read_text(encoding="utf-8", errors="replace")
        if not text.startswith("---"):
            continue
        end = text.find(chr(10) + "---", 3)
        if end == -1:
            continue
        front = text[3:end]
        keys = [m.group(1) for m in RESOURCE_DECLARATION.finditer(front)]
        block = RESOURCES_BLOCK.search(front)
        if block:
            keys += RESOURCES_ITEM.findall(block.group(1))
        if not keys:
            continue
        t = FRONTMATTER_TITLE.search(front)
        entry = (t.group(1) if t else rel, rel)
        for key in dict.fromkeys(keys):
            found.setdefault(key, []).append(entry)
    return found


def shipped_without_route_lines(reason: str) -> list[str]:
    return [
        "## Where to look",
        "",
        "This capability ships, and the proving tests counted above cover it. It has no route "
        f"of its own. {reason}",
        "",
        "- [All capabilities](README.md) — the full index with editions and status",
        "- [Editions and licensing](../../concepts/editions-and-licensing.md) — what each edition includes",
    ]


def render(entry: dict, facts: dict, documented: list[tuple[str, str]] | None = None) -> str:
    key = entry["key"]
    title = entry.get("displayName") or key
    # Never truncate. A registry description is longer than 300 characters
    # precisely when it carries caveats, so a length cut removes the constraint
    # and keeps the opening clause that reads like a feature announcement. All
    # four descriptions this used to cut lost something load-bearing - that
    # cross-tenant disclosure stays a full-severity defect, that control-plane
    # isolation remains mandatory, that durable jobs require a shared store, and what
    # serve.grpc does not cover. OKF sets no length limit on `description`.
    description = " ".join((entry.get("description") or "").split())
    # A capability description is a licensing and safety statement, not a
    # summary: it is where "Preview status never lowers the security severity of
    # cross-tenant disclosure" and "the Fair Core License prohibits providing
    # Honua to third parties as a hosted or managed service" are said. Emitting
    # anything other than the registry's exact words - shortened, reflowed,
    # elided - drops the caveat and keeps the opening clause that reads like a
    # feature announcement. Fail rather than publish a softened claim.
    source_description = " ".join((entry.get("description") or "").split())
    if description != source_description:
        raise SystemExit(
            f"{key}: emitted description differs from the registry. Capability "
            "descriptions carry licensing and severity statements and must be "
            "published verbatim."
        )

    tags = ["capability"]
    for field in ("category", "edition"):
        value = facts.get(field) or entry.get(field)
        if value:
            tags.append(slugify(value))

    lines = [
        "---",
        "type: capability",
        f'title: "{title}"',
    ]
    if description:
        lines.append(f'description: "{description}"')
    lines += [
        f'resource: "honua://capability/{key}"',
        f"tags: [{', '.join(tags)}]",
        "---",
        GENERATED,
        "",
        f"# {title}",
        "",
    ]
    if description:
        lines += [description, ""]

    lines += [
        "| | |",
        "| --- | --- |",
        f"| Capability key | `{key}` |",
    ]
    status = effective_status(entry, facts)
    for label, value in (
        ("Category", facts.get("category") or entry.get("category")),
        ("Edition", facts.get("edition") or entry.get("edition")),
        ("Status", status),
    ):
        if value:
            lines.append(f"| {label} | {value} |")

    maturity = facts.get("maturity") or {}
    if maturity:
        parts = ", ".join(f"{count} {state}" for state, count in sorted(maturity.items()) if count)
        if parts:
            lines.append(f"| Surface maturity | {parts} |")
    if facts.get("entryCount"):
        lines.append(f"| Registry entries | {facts['entryCount']} |")
    if facts.get("provingTestCount"):
        lines.append(f"| Proving tests | {facts['provingTestCount']} |")
    lines.append("")

    lines.append(
        "The facts above come from the server's capability registry and capability matrix, "
        "which are generated from the server's own route catalog and test evidence rather "
        "than from prose."
    )
    lines.append("")
    no_surface = facts.get("noSurface") or {}
    # Somewhere to go. Without this the page ends at a table of counts and an
    # instruction to run a script, which is not an answer for a reader or an agent.
    if documented:
        lines.append("## Documented in")
        lines.append("")
        for label, rel in documented:
            lines.append(f"- [{label}](../../{rel})")
        if status in OPT_IN_STATUS:
            lines += ["", *availability_note(key, status)]
    elif status == "live" and no_surface.get("reasonCode") == "content-negotiation":
        lines.extend(["## How to use it", "", no_surface["reason"], "", "- [All capabilities](README.md)"])
    elif not facts.get("entryCount") and not facts.get("provingTestCount"):
        # No route in the generated feature catalog and no proving test. This is
        # a registry entry for something that is not built, and saying "no page
        # documents it" invites someone to write a page describing a feature
        # that does not exist. A reader asking what this key means deserves the
        # real answer, which is that nothing serves it yet.
        lines.append("## Not implemented yet")
        lines.append("")
        lines.append(
            "No route in the server's generated feature catalog resolves to this capability, "
            "and no test proves it. It is a reserved registry key: it names something the "
            "platform intends to offer and does not offer today, so there is nothing to "
            "document and nothing to call."
        )
        lines.append("")
        lines.append("- [All capabilities](README.md) — the full index, with what each edition includes")
        lines.append("- [Editions and licensing](../../concepts/editions-and-licensing.md)")
    elif status in SUPPORTED_STATUS and no_surface:
        lines += shipped_without_route_lines(no_surface["reason"])
    elif status in PREVIEW_STATUS or not (facts.get("maturity") or {}).get("implemented"):
        # It has routes and tests, but none of those routes is `implemented`
        # maturity - they are all preview or experimental - or the capability
        # itself is marked so. "No page documents this" would read as an
        # oversight and invite a customer page that promotes something the
        # release does not promise. The absence is deliberate.
        lines.append("## Preview")
        lines.append("")
        lines.append(
            f"This capability is **{status}**. It is not covered by the compatibility promise for "
            "the release - so it has no customer-facing page in this bundle, and that is "
            "deliberate rather than an omission. The counts above are real routes and real "
            "tests; what they are not is a commitment."
        )
        lines.append("")
        if status in OPT_IN_STATUS:
            lines += availability_note(key, status)[2:]
            lines.append("")
        lines.append("- [Editions and licensing](../../concepts/editions-and-licensing.md) — what Preview means here")
        lines.append("- [All capabilities](README.md)")
    else:
        # It ships - the table above counts real routes and real tests - and no
        # page claims it. That is a documentation gap, and naming it as one is
        # more useful than an instruction to a contributor.
        lines.append("## Where to look")
        lines.append("")
        lines.append(
            "This capability ships - the counts above are routes in the server's generated "
            "feature catalog and tests that prove them - but no page in this bundle documents "
            "it yet. Until one does:"
        )
        lines.append("")
        lines.append("- [All capabilities](README.md) — the full index with editions and status")
        lines.append("- [Editions and licensing](../../concepts/editions-and-licensing.md) — what each edition includes")
        lines.append("- [Capability matrix](../../gis/data/capability-matrix.v1.json) — the generated evidence for this key")
    return "\n".join(lines).rstrip() + "\n"


def opt_in_exempt_manifest_ids() -> frozenset[str]:
    """Read runtime IDs with optInRequired = false from the shared capability projection."""
    if PROJECTION_PATH.exists():
        projection = load(PROJECTION_PATH).get("manifestProjection")
        if isinstance(projection, list) and projection:
            return frozenset(
                entry["manifestId"]
                for entry in projection
                if not entry.get("optInRequired")
            )
    text = REGISTRY_PATH.read_text(encoding="utf-8")
    match = REQUIRES_OPT_IN_EXEMPT_BLOCK.search(text)
    if not match:
        raise SystemExit(
            f"Could not parse 'RequiresOptIn = id is not (...)' from {REGISTRY_PATH}."
        )
    return frozenset(QUOTED_ID.findall(match.group("body")))


def _enabled_by_default_lines(always_on_ids: list[str], opt_in_ids: list[str]) -> list[str]:
    if not opt_in_ids:
        return [
            "These runtime IDs are **enabled by default** (no "
            "`Capabilities:Experimental:*:Enabled` switch is required). Check "
            "`GET /api/v1/capabilities/manifest` for runtime availability; edition "
            "licensing still applies.",
            "",
            *[f"- `{manifest_id}`: enabled by default." for manifest_id in always_on_ids],
        ]
    return [
        "These runtime IDs are **enabled by default** (no "
        "`Capabilities:Experimental:*:Enabled` switch is required); edition "
        "licensing still applies:",
        "",
        *[f"- `{manifest_id}`: enabled by default." for manifest_id in always_on_ids],
        "",
    ]


def _opt_in_switch_lines(opt_in_ids: list[str]) -> list[str]:
    lines = [
        "Read the following runtime IDs in `GET /api/v1/capabilities/manifest` before "
        "calling their routes. `available: true` means the routes are served. "
        "`available: false` with `reasonCode: experimental-disabled` means they return "
        "404 until the corresponding switch below is `true` (or the global "
        "`Capabilities:Experimental:Enabled`). Edition licensing still applies.",
        "",
    ]
    for manifest_id in opt_in_ids:
        lines.append(
            f"- `{manifest_id}`: `Capabilities:Experimental:{manifest_id}:Enabled`, "
            f"or container environment variable `Capabilities__Experimental__{manifest_id}__Enabled`."
        )
    return lines + ["", "A POSIX shell cannot `export` a name containing `.` or `-`."]


def _resolve_manifest_switch_groups(key: str) -> tuple[list[str], list[str]]:
    if PROJECTION_PATH.exists():
        projection = load(PROJECTION_PATH).get("manifestProjection")
        if isinstance(projection, list):
            matched = sorted(
                (item for item in projection if item.get("capabilityKey") == key),
                key=lambda item: item["manifestId"],
            )
            return (
                [item["manifestId"] for item in matched if not item.get("optInRequired")],
                [item["manifestId"] for item in matched if item.get("optInRequired")],
            )
    manifest_ids = sorted({
        entry["manifestId"] for entry in load(CROSSWALK_PATH).get("entries", [])
        if entry.get("capability") == key
    })
    exempt = opt_in_exempt_manifest_ids()
    return [mid for mid in manifest_ids if mid in exempt], [mid for mid in manifest_ids if mid not in exempt]


def availability_note(key: str, status: str) -> list[str]:
    """Tell a reader or agent how to find out whether a not-GA capability is on."""
    always_on_ids, opt_in_ids = _resolve_manifest_switch_groups(key)
    lines = ["## Availability", "", f"Status is **{status}**."]
    if not always_on_ids and not opt_in_ids:
        return lines + [
            "This capability has no runtime manifest ID in the published crosswalk. "
            "Do not infer a per-capability experimental switch from its licensing key.",
        ]
    if always_on_ids:
        lines += _enabled_by_default_lines(always_on_ids, opt_in_ids)
    if opt_in_ids:
        lines += _opt_in_switch_lines(opt_in_ids)
    return lines



def render_index(entries: list[tuple[str, str, str, str, str]]) -> str:
    lines = [
        "---",
        "type: index",
        'title: "Capability concepts"',
        'description: "One concept per entry in the server capability registry: what it is, which edition carries it, and how mature its surfaces are."',
        "tags: [capability, registry, generated]",
        "---",
        GENERATED,
        "",
        "# Capability concepts",
        "",
        "Every capability the server declares, as a concept an agent can traverse. Each page's",
        "`resource` is the stable capability key (`honua://capability/<key>`), which is the same",
        "identity the capability matrix, the licensing registry and the route mapping use — so an",
        "answer found here joins to the evidence without a name lookup.",
        "",
        "Each page carries the registry's own facts for one capability — category, edition,",
        "lifecycle status and surface maturity — and links to the pages that document it.",
        "How the bundle is shaped — frontmatter, concept types, capability identity — is",
        "described in [Open Knowledge Format](../README.md).",
        "",
        "A capability appearing here is not a statement that it is generally available.",
        "**Status** is the registry's own lifecycle value, and a fifth of these are not GA:",
        "`preview` and `experimental` capabilities carry usage restrictions stated in full on",
        "each page. Some entitlement keys are deliberately not published here at all.",
        "",
        "| Capability | Category | Edition | Status |",
        "| --- | --- | --- | --- |",
    ]
    for key, title, category, edition, status in entries:
        # A table that omits status presents a Preview capability exactly like a
        # GA one. Column order puts it last so it reads as a qualifier on the row.
        label = f"**{status}**" if status and status.lower() != "ga" else (status or "—")
        lines.append(
            f"| [{title}]({key}.md) | {category or '—'} | {edition or '—'} | {label} |"
        )
    lines.append("")
    return "\n".join(lines).rstrip() + "\n"


def build() -> dict[str, str]:
    keys = load(KEYS_PATH)
    matrix = load(MATRIX_PATH)
    entries = keys["capabilities"] if isinstance(keys, dict) else keys
    facts_by_key = {c["key"]: c for c in matrix.get("capabilities", [])}

    written: dict[str, str] = {}
    documented = documented_in(REPO_ROOT / "docs")
    index_rows = []
    for entry in sorted(entries, key=lambda e: e["key"]):
        key = entry["key"]
        status = (facts_by_key.get(key, {}).get("status") or entry.get("status") or "").lower()
        if status in UNPUBLISHED_STATUS:
            continue
        facts = facts_by_key.get(key, {})
        written[f"{key}.md"] = render(entry, facts, documented.get(key))
        index_rows.append((
            key,
            entry.get("displayName") or key,
            facts.get("category") or entry.get("category"),
            facts.get("edition") or entry.get("edition"),
            effective_status(entry, facts),
        ))
    written["README.md"] = render_index(index_rows)
    return written


def report() -> int:
    """Print which capabilities the prose names, without committing the answer.

    Baking this into the pages would make every capability concept depend on
    every page in the bundle, so an unrelated documentation edit would restale
    all 117. As a report it stays useful and costs nothing.
    """
    keys = load(KEYS_PATH)
    entries = keys["capabilities"] if isinstance(keys, dict) else keys
    pages = {p: p.read_text(encoding="utf-8", errors="replace") for p in bundle_pages()}

    undocumented = []
    for entry in sorted(entries, key=lambda e: e["key"]):
        key = entry["key"]
        cites = citing_pages(key, entry.get("displayName") or key, pages)
        if cites:
            print(f"{key:<44} {len(cites)} page(s)")
        else:
            undocumented.append(key)
    print()
    print(
        f"{len(undocumented)} of {len(entries)} capabilities are named by no page inside the "
        "documentation bundle:"
    )
    for key in undocumented:
        print(f"  {key}")
    return 0


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="fail if the concepts are stale")
    parser.add_argument(
        "--report",
        action="store_true",
        help="print which capabilities the prose names, and which none does",
    )
    args = parser.parse_args(argv)

    if args.report:
        return report()

    rendered = build()

    if args.check:
        existing = {p.name: p.read_text(encoding="utf-8") for p in OUT_DIR.glob("*.md")} if OUT_DIR.is_dir() else {}
        if existing != rendered:
            added = sorted(set(rendered) - set(existing))
            removed = sorted(set(existing) - set(rendered))
            changed = sorted(k for k in set(rendered) & set(existing) if rendered[k] != existing[k])
            print(
                "::error::docs/okf/capabilities is stale. Run "
                "'python3 scripts/ci/generate-capability-concepts.py' and commit the result.",
                file=sys.stderr,
            )
            for label, names in (("added", added), ("removed", removed), ("changed", changed)):
                if names:
                    print(f"  {label}: {', '.join(names[:8])}{' …' if len(names) > 8 else ''}", file=sys.stderr)
            return 1
        print(f"Capability concepts are current: {len(rendered)} page(s).")
        return 0

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    for stale in OUT_DIR.glob("*.md"):
        if stale.name not in rendered:
            stale.unlink()
    for name, text in rendered.items():
        (OUT_DIR / name).write_text(text, encoding="utf-8", newline="\n")
    print(f"Wrote {len(rendered)} capability concept(s) to docs/okf/capabilities/.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
