"""Shards that PR Gate runs on top of the cap and outside the time budget.

A `run_all` answer has no routing signal for the tests that cross every protocol: the write
round-trips and the read-parity suite. Ranked like any other shard they fall past the cap. The
shard map's `always_on_run_all` names those test classes; the shards whose filters run them join
every `run_all` selection.

A shard's `paths` follow folders, but some source files serve features whose tests live in other
folders. The shard map's `source_test_pins` names such files and the test classes that prove them; a
change to a listed file adds the shards of those classes to any selection.

Pinned shards run on top of the cap and outside the time budget. A named class that no shard runs is
an error, so a rename cannot silently drop a pin.
"""

from __future__ import annotations

from typing import Any, Callable, NamedTuple, Sequence

RUN_ALL_PINS_KEY = "always_on_run_all"
SOURCE_PINS_KEY = "source_test_pins"


class PinError(ValueError):
    """A pinned test class is run by no non-advisory shard."""


class ClassRunner(NamedTuple):
    """Answers whether a shard's own `dotnet test --filter` runs a declared test class."""

    coverage: Any
    runnable_methods: Callable[[str, dict[str, Any]], list[str]]
    shard_projects: Callable[[dict[str, Any]], list[str]]

    def runs(self, shard: dict[str, Any], declaration: tuple[str, dict[str, Any]]) -> bool:
        fqn, entry = declaration
        if entry["csproj"] not in self.shard_projects(shard):
            return False
        return any(
            self.coverage.shard_claims(shard["filter"], f"{entry.get('fqn', fqn)}.{method}")
            for method in self.runnable_methods(fqn, entry)
        )


def source_tests(config: dict[str, Any], changed_files: Sequence[str]) -> list[str]:
    """Test classes `source_test_pins` names for the changed files, once each, in declaration order."""
    names = [
        class_name
        for pin in config.get(SOURCE_PINS_KEY) or []
        if any(changed.startswith(tuple(pin["paths"])) for changed in changed_files)
        for class_name in pin["tests"]
    ]
    return list(dict.fromkeys(names))


def resolve(config: dict[str, Any], class_names: Sequence[str], classes: dict[str, dict[str, Any]],
            runner: ClassRunner) -> list[str]:
    """Non-advisory shards that run one of the named classes, in declaration order."""
    pinned: list[str] = []
    for class_name in class_names:
        declarations = [item for item in classes.items() if item[0].rsplit(".", 1)[-1] == class_name]
        owners = [
            shard["name"]
            for shard in config["shards"]
            if not shard.get("advisory", False) and any(runner.runs(shard, item) for item in declarations)
        ]
        if not owners:
            raise PinError(f"the shard map pins {class_name}, which no non-advisory shard runs")
        pinned += [name for name in owners if name not in pinned]
    return pinned
