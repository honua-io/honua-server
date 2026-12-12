"""Shards that join every capped `run_all` selection in PR Gate.

A `run_all` answer has no routing signal for the tests that cross every protocol: the write
round-trips and the read-parity suite. Ranked like any other shard they fall past the cap. The
shard map's `always_on_run_all` names those test classes; the shards whose filters run them join
every `run_all` selection on top of the cap and outside the time budget. A named class that no
shard runs is an error, so a rename cannot silently drop the pin.
"""

from __future__ import annotations

from typing import Any, Callable, NamedTuple

RUN_ALL_PINS_KEY = "always_on_run_all"


class PinError(ValueError):
    """A class named in `always_on_run_all` is run by no non-advisory shard."""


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


def resolve(config: dict[str, Any], classes: dict[str, dict[str, Any]], runner: ClassRunner) -> list[str]:
    """Non-advisory shards that run a class named in `always_on_run_all`, in declaration order."""
    pinned: list[str] = []
    for class_name in config.get(RUN_ALL_PINS_KEY) or []:
        declarations = [item for item in classes.items() if item[0].rsplit(".", 1)[-1] == class_name]
        owners = [
            shard["name"]
            for shard in config["shards"]
            if not shard.get("advisory", False) and any(runner.runs(shard, item) for item in declarations)
        ]
        if not owners:
            raise PinError(f"{RUN_ALL_PINS_KEY} names {class_name}, which no non-advisory shard runs")
        pinned += [name for name in owners if name not in pinned]
    return pinned
