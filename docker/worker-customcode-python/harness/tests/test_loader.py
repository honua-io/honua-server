from __future__ import annotations

import pytest

from honua_customcode_harness.loader import EntrypointError, load_entrypoint


def _write_tool(root, body: str, name: str = "mytool.py") -> None:
    (root / name).write_text(body, encoding="utf-8")


def test_load_entrypoint_resolves_callable(tmp_path) -> None:
    _write_tool(
        tmp_path,
        "def execute(context):\n    return 'ran'\n",
    )
    func = load_entrypoint(tmp_path, "mytool:execute")
    assert func(None) == "ran"


def test_load_entrypoint_missing_module(tmp_path) -> None:
    with pytest.raises(EntrypointError, match="import"):
        load_entrypoint(tmp_path, "nope_module:execute")


def test_load_entrypoint_missing_func(tmp_path) -> None:
    _write_tool(tmp_path, "def other():\n    pass\n")
    with pytest.raises(EntrypointError, match="no attribute"):
        load_entrypoint(tmp_path, "mytool:execute")


def test_load_entrypoint_non_callable(tmp_path) -> None:
    _write_tool(tmp_path, "execute = 42\n")
    with pytest.raises(EntrypointError, match="non-callable"):
        load_entrypoint(tmp_path, "mytool:execute")


@pytest.mark.parametrize("bad", ["nocolon", ":func", "mod:"])
def test_load_entrypoint_malformed_spec(tmp_path, bad: str) -> None:
    with pytest.raises(EntrypointError):
        load_entrypoint(tmp_path, bad)


@pytest.mark.parametrize("code", [0, 1])
def test_load_entrypoint_module_level_sys_exit_raises_entrypoint_error(
    tmp_path, monkeypatch, code: int
) -> None:
    import sys

    module_name = f"sys_exit_tool_{code}"
    monkeypatch.setattr(sys, "path", list(sys.path))
    monkeypatch.delitem(sys.modules, module_name, raising=False)
    _write_tool(
        tmp_path,
        f"import sys\nsys.exit({code})\ndef execute(context):\n    return 'never'\n",
        name=f"{module_name}.py",
    )

    try:
        with pytest.raises(EntrypointError, match=str(code)):
            load_entrypoint(tmp_path, f"{module_name}:execute")
    finally:
        sys.modules.pop(module_name, None)


def test_load_entrypoint_baked_parent_sys_exit_raises_entrypoint_error(
    tmp_path, monkeypatch
) -> None:
    import sys

    pkg_name = "baked_sys_exit_pkg"
    monkeypatch.setattr(sys, "path", list(sys.path))
    for name in [n for n in sys.modules if n == pkg_name or n.startswith(f"{pkg_name}.")]:
        monkeypatch.delitem(sys.modules, name, raising=False)
    pkg_dir = tmp_path / pkg_name
    pkg_dir.mkdir()
    (pkg_dir / "__init__.py").write_text("import sys\nsys.exit(0)\n", encoding="utf-8")
    (pkg_dir / "mod.py").write_text("def execute(context):\n    return 'never'\n", encoding="utf-8")

    try:
        with pytest.raises(EntrypointError, match="0"):
            load_entrypoint(tmp_path, f"{pkg_name}.mod:execute", require_under_root=True)
    finally:
        for name in [n for n in sys.modules if n == pkg_name or n.startswith(f"{pkg_name}.")]:
            sys.modules.pop(name, None)


def test_harness_exits_harness_error_when_tool_module_calls_sys_exit_zero(
    tmp_path, monkeypatch
) -> None:
    import sys

    from honua_customcode_harness.harness import EXIT_HARNESS_ERROR, run

    monkeypatch.setattr(sys, "path", list(sys.path))
    module_name = "harness_sys_exit_top_level"
    monkeypatch.delitem(sys.modules, module_name, raising=False)

    def clone_fn(_repo_url, _git_ref, dest) -> None:
        dest.mkdir(parents=True, exist_ok=True)
        (dest / f"{module_name}.py").write_text(
            "import sys\nsys.exit(0)\ndef execute(context):\n    return None\n",
            encoding="utf-8",
        )

    class _Uploader:
        def __init__(self, _prefix: str) -> None:
            pass

        def upload(self, _artifacts) -> list:
            return []

    env = {
        "HONUA_BASE_URL": "https://api.honua.test",
        "HONUA_JOB_TOKEN": "scoped-token",
        "CUSTOMCODE_REPO_URL": "https://github.com/acme/tool.git",
        "CUSTOMCODE_GIT_REF": "d" * 40,
        "CUSTOMCODE_ENTRYPOINT": f"{module_name}:execute",
        "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/jobs/1",
        "CUSTOMCODE_PARAMS_JSON": "{}",
    }
    try:
        rc = run(
            env=env,
            source_root=tmp_path / "src",
            workdir=tmp_path / "out",
            client_factory=lambda _b, _t: object(),
            uploader_factory=_Uploader,
            clone_fn=clone_fn,
            restore_fn=lambda _r, _m: None,
            strip_env=False,
        )
    finally:
        sys.modules.pop(module_name, None)

    assert rc == EXIT_HARNESS_ERROR


def test_harness_exits_harness_error_when_activate_dependencies_calls_sys_exit_zero(
    tmp_path, monkeypatch
) -> None:
    import sys

    from honua_customcode_harness.harness import EXIT_HARNESS_ERROR, run

    monkeypatch.setattr(sys, "path", list(sys.path))
    restored = tmp_path / "python-deps"
    restored.mkdir()
    (restored / "exit_zero.pth").write_text("import sys; sys.exit(0)\n", encoding="utf-8")

    def clone_fn(_repo_url, _git_ref, dest) -> None:
        dest.mkdir(parents=True, exist_ok=True)
        (dest / "tool_after_pth.py").write_text("def execute(context):\n    return None\n", encoding="utf-8")

    class _Uploader:
        def __init__(self, _prefix: str) -> None:
            pass

        def upload(self, _artifacts) -> list:
            return []

    env = {
        "HONUA_BASE_URL": "https://api.honua.test",
        "HONUA_JOB_TOKEN": "scoped-token",
        "CUSTOMCODE_REPO_URL": "https://github.com/acme/tool.git",
        "CUSTOMCODE_GIT_REF": "d" * 40,
        "CUSTOMCODE_ENTRYPOINT": "tool_after_pth:execute",
        "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/jobs/1",
        "CUSTOMCODE_PARAMS_JSON": "{}",
    }
    try:
        rc = run(
            env=env,
            source_root=tmp_path / "src",
            workdir=tmp_path / "out",
            client_factory=lambda _b, _t: object(),
            uploader_factory=_Uploader,
            clone_fn=clone_fn,
            restore_fn=lambda _r, _m: restored,
            strip_env=False,
        )
    finally:
        sys.modules.pop("tool_after_pth", None)

    assert rc == EXIT_HARNESS_ERROR
