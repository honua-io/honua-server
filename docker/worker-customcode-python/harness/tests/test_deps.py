from __future__ import annotations

import json
import subprocess
import sys
import zipfile
from pathlib import Path

import pytest

from honua_customcode_harness.deps import (
    DepsRestoreError,
    activate_dependencies,
    restore_requirements,
)
from honua_customcode_harness.harness import EXIT_OK, run


@pytest.fixture
def source_root(tmp_path) -> Path:
    root = tmp_path / "src"
    root.mkdir()
    return root


@pytest.fixture
def isolated_imports(monkeypatch):
    """Undo the import-state changes that loading a tool makes."""
    monkeypatch.setattr(sys, "path", list(sys.path))
    loaded = set(sys.modules)
    yield
    for name in set(sys.modules) - loaded:
        del sys.modules[name]


def _write_wheel(directory: Path, name: str, files: dict[str, str]) -> Path:
    """Write a minimal wheel so a real pip run needs neither network nor build tools."""
    info = f"{name}-1.0.dist-info"
    contents = files | {
        f"{info}/METADATA": f"Metadata-Version: 2.1\nName: {name}\nVersion: 1.0\n",
        f"{info}/WHEEL": "Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n",
    }
    record = "".join(f"{path},,\n" for path in [*contents, f"{info}/RECORD"])
    wheel = directory / f"{name}-1.0-py3-none-any.whl"
    with zipfile.ZipFile(wheel, "w") as archive:
        for path, text in (contents | {f"{info}/RECORD": record}).items():
            archive.writestr(path, text)
    return wheel


def test_no_manifest_is_noop(source_root) -> None:
    assert restore_requirements(source_root, None) is None


def test_restore_runs_pip_for_manifest(source_root) -> None:
    user_manifest = source_root / "requirements.txt"
    user_manifest.write_text("requests==2.31.0  # pin\n", encoding="utf-8")
    calls = []
    sanitized_contents = []

    def fake_runner(cmd, **kwargs):
        calls.append(cmd)
        sanitized_contents.append(Path(cmd[-1]).read_text(encoding="utf-8"))
        return subprocess.CompletedProcess(cmd, 0, stdout="ok", stderr="")

    site_packages = restore_requirements(source_root, "requirements.txt", runner=fake_runner)
    deps_root = source_root.with_name("python-deps")
    assert site_packages is not None and site_packages.is_relative_to(deps_root)
    assert calls[0][calls[0].index("--python") + 1] == str(deps_root / "bin" / "python")
    assert "--isolated" in calls[0]
    assert "--only-binary=:all:" in calls[0]
    assert calls[0][-2] == "-r"
    sanitized_path = Path(calls[0][-1])
    assert sanitized_path.is_relative_to(deps_root)
    assert sanitized_path != user_manifest
    assert sanitized_contents == ["requests==2.31.0\n"]


def test_missing_manifest_raises(source_root) -> None:
    with pytest.raises(DepsRestoreError, match="not found"):
        restore_requirements(source_root, "nope.txt")


def test_manifest_escape_rejected(source_root) -> None:
    with pytest.raises(DepsRestoreError, match="escapes"):
        restore_requirements(source_root, "../evil.txt")


def test_pip_failure_raises(source_root) -> None:
    (source_root / "requirements.txt").write_text("bad-pkg\n", encoding="utf-8")

    def fake_runner(cmd, **kwargs):
        return subprocess.CompletedProcess(cmd, 1, stdout="", stderr="resolution failed")

    with pytest.raises(DepsRestoreError, match="pip install"):
        restore_requirements(source_root, "requirements.txt", runner=fake_runner)


def test_restore_passes_timeout_to_pip(source_root, monkeypatch) -> None:
    monkeypatch.setenv("HONUA_PIP_TIMEOUT_SECONDS", "90.0")
    (source_root / "requirements.txt").write_text("requests==2.31.0\n", encoding="utf-8")
    seen: list[float | None] = []

    def fake_runner(cmd, **kwargs):
        seen.append(kwargs.get("timeout"))
        return subprocess.CompletedProcess(cmd, 0, stdout="ok", stderr="")

    restore_requirements(source_root, "requirements.txt", runner=fake_runner)
    assert seen == [90.0]


def test_restore_default_passes_positive_timeout_to_pip(source_root) -> None:
    (source_root / "requirements.txt").write_text("requests==2.31.0\n", encoding="utf-8")
    seen: list[object] = []

    def fake_runner(cmd, **kwargs):
        seen.append(kwargs.get("timeout"))
        return subprocess.CompletedProcess(cmd, 0, stdout="ok", stderr="")

    restore_requirements(source_root, "requirements.txt", runner=fake_runner)
    assert len(seen) == 1 and isinstance(seen[0], (int, float)) and seen[0] > 0


def test_restore_translates_timeout_expired(source_root, monkeypatch) -> None:
    monkeypatch.setenv("HONUA_PIP_TIMEOUT_SECONDS", "2.5")
    (source_root / "requirements.txt").write_text("requests==2.31.0\n", encoding="utf-8")

    def fake_runner(cmd, **kwargs):
        raise subprocess.TimeoutExpired(cmd, kwargs.get("timeout"))

    with pytest.raises(DepsRestoreError, match="timed out"):
        restore_requirements(source_root, "requirements.txt", runner=fake_runner)


def test_restore_runs_pip_without_job_credentials(source_root, monkeypatch) -> None:
    (source_root / "requirements.txt").write_text("requests==2.31.0\n", encoding="utf-8")
    monkeypatch.setenv("HONUA_JOB_TOKEN", "scoped")
    monkeypatch.setenv("HONUA_JOB_REDEMPTION_CODE", "code")
    monkeypatch.setenv("PIP_INDEX_URL", "https://attacker.invalid/simple")
    monkeypatch.setenv("PIP_EXTRA_INDEX_URL", "https://attacker.invalid/extra")
    monkeypatch.setenv("PIP_FIND_LINKS", "https://attacker.invalid/links")
    monkeypatch.setenv("PIP_TRUSTED_HOST", "attacker.invalid")
    monkeypatch.setenv("PIP_CONSTRAINT", "/tmp/attacker-constraints.txt")
    monkeypatch.setenv("PIP_TARGET", "/tmp/evil-target")
    seen = {}

    def fake_runner(cmd, **kwargs):
        seen["env"] = kwargs.get("env")
        return subprocess.CompletedProcess(cmd, 0, stdout="ok", stderr="")

    restore_requirements(source_root, "requirements.txt", runner=fake_runner)
    assert seen["env"] is not None
    assert "HONUA_JOB_TOKEN" not in seen["env"] and "HONUA_JOB_REDEMPTION_CODE" not in seen["env"]
    assert not any(name.upper().startswith("PIP_") for name in seen["env"])


@pytest.mark.parametrize(
    "line",
    [
        "--index-url https://attacker.invalid/simple",
        "-i https://attacker.invalid/simple",
        "--extra-index-url https://attacker.invalid/simple",
        "--find-links https://attacker.invalid/wheels",
        "-f https://attacker.invalid/wheels",
        "--trusted-host attacker.invalid",
        "-e git+https://attacker.invalid/repo.git",
        "-r other.txt",
        "requests==2.31.0 --extra-index-url=https://attacker.invalid/simple",
        "requests==2.31.0 \\\n  --index-url https://attacker.invalid/simple",
        "# c1 \\ \n--extra-index-url https://attacker.invalid/simple",
        "# c2 \\ \n--no-binary :all:",
        "# c3 \\ \ngit+https://attacker.invalid/pwn.git",
        "# c4 \\ \n-r /etc/hostname",
        "# comment with trailing backslash \\",
        "requests==2.31.0 \\",
        ".",
        "..",
        "pkg @ .",
        "evil-1.0.tar.gz",
        "evil-1.0.tar.gz==1.0",
        "evil-1.0.zip",
        "evil.tgz",
        "pkg @ ${ENV_VAR}",
        "# comment with ${ENV_VAR}",
        "requests==2.31.0 --hash=md5:d41d8cd98f00b204e9800998ecf8427e",
        "requests==2.31.0 --hash=sha256:deadbeef",
        "requests==2.31.0\r--extra-index-url https://attacker.invalid/simple",
        "requests==2.31.0\u2028--extra-index-url https://attacker.invalid/simple",
        "requests==2.31.0\u2029--extra-index-url https://attacker.invalid/simple",
        "requests==2.31.0\x85--extra-index-url https://attacker.invalid/simple",
        "git+https://attacker.invalid/repo.git@main",
        "pkg @ https://attacker.invalid/pkg.whl",
        "pkg @ file:///tmp/pkg.whl",
        "https://attacker.invalid/pkg-1.0-py3-none-any.whl",
        "/tmp/outside-1.0-py3-none-any.whl",
        "../outside-1.0-py3-none-any.whl",
        "pkg @ missing-1.0-py3-none-any.whl",
    ],
)
def test_unsafe_manifest_entries_rejected_before_pip(source_root, line: str) -> None:
    (source_root / "requirements.txt").write_text(f"{line}\n", encoding="utf-8")

    def must_not_run(*_args, **_kwargs):
        raise AssertionError("pip must not execute for disallowed manifest entries")

    with pytest.raises(DepsRestoreError, match="disallowed|local wheel"):
        restore_requirements(source_root, "requirements.txt", runner=must_not_run)


def _make_pip_context():
    from pip._internal.commands.install import InstallCommand
    from pip._internal.models.search_scope import SearchScope

    opts, _ = InstallCommand("install", "").parse_args(["--only-binary=:all:"])
    scope = SearchScope.create(find_links=[], index_urls=["https://pypi.org/simple"], no_index=False)

    class _Finder:
        def __init__(self) -> None:
            self.search_scope = scope
            self.find_links: list[str] = []
            self.index_urls = list(scope.index_urls)
            self.format_control = opts.format_control
            self.release_control = getattr(opts, "release_control", None)

    return opts, _Finder()


def test_combined_comment_continuation_bypass_rejected_and_parsed_by_pip(source_root) -> None:
    req_file = pytest.importorskip("pip._internal.req.req_file")
    session_mod = pytest.importorskip("pip._internal.network.session")

    bypass = (
        "# c1 \\ \n"
        "--extra-index-url https://attacker.invalid/simple\n"
        "# c2 \\ \n"
        "--no-binary :all:\n"
        "# c3 \\ \n"
        "git+https://attacker.invalid/pwn.git\n"
        "# c4 \\ \n"
        "-r /etc/hostname\n"
    )
    manifest = source_root / "requirements.txt"
    manifest.write_text(bypass, encoding="utf-8")

    # Confirm the unvalidated file really alters pip options and adds VCS reqs.
    raw_opts, raw_finder = _make_pip_context()
    raw_parsed = list(
        req_file.parse_requirements(
            str(manifest),
            session=session_mod.PipSession(),
            options=raw_opts,
            finder=raw_finder,
        )
    )
    assert "git+https://attacker.invalid/pwn.git" in [item.requirement for item in raw_parsed]
    assert "https://attacker.invalid/simple" in raw_finder.search_scope.index_urls
    assert raw_finder.format_control.no_binary == {":all:"}
    assert raw_finder.format_control.only_binary == set()

    def must_not_run(*_args, **_kwargs):
        raise AssertionError("pip must not execute for bypass manifest")

    with pytest.raises(DepsRestoreError, match="disallowed"):
        restore_requirements(source_root, "requirements.txt", runner=must_not_run)


def _assert_sanitized_pip_parse(sanitized_path: Path, digest: str) -> None:
    req_file = pytest.importorskip("pip._internal.req.req_file")
    session_mod = pytest.importorskip("pip._internal.network.session")

    pip_opts, pip_finder = _make_pip_context()
    parsed = list(
        req_file.parse_requirements(
            str(sanitized_path),
            session=session_mod.PipSession(),
            options=pip_opts,
            finder=pip_finder,
        )
    )
    assert [item.requirement for item in parsed] == [
        "requests==2.31.0",
        'tomli>=2.0; python_version < "3.11"',
    ]
    assert parsed[0].options == {"hashes": {"sha256": [digest]}}
    assert pip_finder.search_scope.index_urls == ["https://pypi.org/simple"]
    assert pip_finder.search_scope.find_links == []
    assert pip_finder.format_control.no_binary == set()
    assert pip_finder.format_control.only_binary == {":all:"}


def test_hashed_requirement_markers_and_comments_allowed_and_match_pip(source_root) -> None:
    digest = "58cd2187c01e70e6e26505bca751777aa9f2ee0b7f4300988b709f44e013003f"
    (source_root / "requirements.txt").write_text(
        "# pinned dependency\r\n"
        f"requests==2.31.0 --hash=sha256:{digest.upper()}  # wheel\r\n"
        'tomli>=2.0; python_version < "3.11"\r\n',
        encoding="utf-8",
    )
    calls = []
    sanitized_text = []

    def fake_runner(cmd, **kwargs):
        calls.append((cmd, kwargs.get("cwd")))
        sanitized_path = Path(cmd[-1])
        sanitized_text.append(sanitized_path.read_text(encoding="utf-8"))
        _assert_sanitized_pip_parse(sanitized_path, digest)
        return subprocess.CompletedProcess(cmd, 0, stdout="ok", stderr="")

    restore_requirements(source_root, "requirements.txt", runner=fake_runner)
    assert len(calls) == 1
    assert calls[0][1] == str(source_root.resolve())
    assert sanitized_text == [
        f"requests==2.31.0 --hash=sha256:{digest}\n"
        'tomli>=2.0; python_version < "3.11"\n'
    ]


def test_restore_fails_when_environment_cannot_be_created(source_root) -> None:
    (source_root / "requirements.txt").write_text("", encoding="utf-8")
    source_root.with_name("python-deps").write_text("not a directory", encoding="utf-8")
    with pytest.raises(DepsRestoreError, match="dependency environment"):
        restore_requirements(source_root, "requirements.txt")


def test_activation_ranks_restored_packages_between_stdlib_and_preinstalled(
    tmp_path, monkeypatch
) -> None:
    restored = tmp_path / "restored"
    restored.mkdir()
    monkeypatch.setattr("site.getsitepackages", lambda: ["/preinstalled"])
    monkeypatch.setattr(sys, "path", ["/stdlib", "/preinstalled"])

    activate_dependencies(restored)

    assert sys.path == ["/stdlib", str(restored), "/preinstalled"]


_PROBE_TOOL = (
    "import json, os\n"
    "import honua_probe_extra\n"
    "def execute(context):\n"
    "    (context.workdir / 'probe.json').write_text(json.dumps({\n"
    "        'value': honua_probe_extra.VALUE,\n"
    "        'file': honua_probe_extra.__file__,\n"
    "        'saw_token': os.environ['PROBE_SAW_TOKEN'],\n"
    "    }))\n"
)


def _write_probe_wheel(tmp_path: Path) -> Path:
    """A wheel whose .pth file records whether the job token was visible at import."""
    return _write_wheel(
        tmp_path,
        "honua_probe_extra",
        {
            "honua_probe_extra.py": "VALUE = 42\n",
            "honua_probe_extra.pth": (
                "import os; os.environ['PROBE_SAW_TOKEN'] = str('HONUA_JOB_TOKEN' in os.environ)\n"
            ),
        },
    )


class _DiscardingUploader:
    def __init__(self, _output_prefix: str) -> None:
        pass

    def upload(self, _artifacts) -> list:
        return []


def _set_probe_job_environment(monkeypatch) -> None:
    monkeypatch.setenv("PROBE_SAW_TOKEN", "unset")
    for name, value in {
        "HONUA_BASE_URL": "https://api.honua.test",
        "HONUA_JOB_TOKEN": "scoped-token",
        "CUSTOMCODE_REPO_URL": "https://github.com/acme/tool.git",
        "CUSTOMCODE_GIT_REF": "d" * 40,
        "CUSTOMCODE_ENTRYPOINT": "probe_tool:execute",
        "CUSTOMCODE_DEPS_MANIFEST": "requirements.txt",
        "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/jobs/1",
        "CUSTOMCODE_PARAMS_JSON": "{}",
    }.items():
        monkeypatch.setenv(name, value)


def test_job_imports_restored_dependency_without_touching_the_system_interpreter(
    tmp_path, monkeypatch, isolated_imports
) -> None:
    def clone_fn(_repo_url, _git_ref, dest: Path) -> None:
        dest.mkdir()
        wheel = _write_probe_wheel(dest)
        (dest / "probe_tool.py").write_text(_PROBE_TOOL, encoding="utf-8")
        (dest / "requirements.txt").write_text(f"{wheel.name}\n", encoding="utf-8")

    _set_probe_job_environment(monkeypatch)

    exit_code = run(
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda _base_url, _token: object(),
        uploader_factory=_DiscardingUploader,
        clone_fn=clone_fn,
    )

    assert exit_code == EXIT_OK
    probe = json.loads((tmp_path / "out" / "probe.json").read_text(encoding="utf-8"))
    assert probe["value"] == 42
    assert Path(probe["file"]).is_relative_to(tmp_path / "python-deps")
    assert probe["saw_token"] == "False"
