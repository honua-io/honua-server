"""Shared path classification helpers for CI review scripts."""


def is_test_path(file_path: str) -> bool:
    """Return True if the file path is considered test code."""
    normalized = file_path.replace("\\", "/").lower()
    if normalized.startswith("tests/") or "/tests/" in normalized:
        return True
    if normalized.startswith("test/") or "/test/" in normalized:
        return True
    if normalized.endswith(".tests.cs") or normalized.endswith(".test.cs"):
        return True
    if ".tests." in normalized or ".test." in normalized:
        return True
    return False
