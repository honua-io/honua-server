#!/usr/bin/env python3
"""Offline checks for required image preparation, registry identity and failures."""
import os
from pathlib import Path
import re
import subprocess
import tempfile
import textwrap

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "scripts/ci/prepare-testcontainer-images.sh"
PIN16 = "mirror.gcr.io/postgis/postgis:16-3.4@sha256:44126d872ac91993766c341e369c539e8196614321765d36a6f1bab0419a5fa5"
RYUK = "mirror.gcr.io/testcontainers/ryuk:0.14.0@sha256:7c1a8a9a47c780ed0f983770a662f80deb115d95cce3e2daa3d12115b8cd28f0"
workflow = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
UNCONDITIONAL_POSTGIS_SERVICES = 5
assert workflow.count("image: " + PIN16) == UNCONDITIONAL_POSTGIS_SERVICES
conditional_postgis = "image: ${{ toJSON(matrix.needs_postgres) != 'false' && '" + PIN16 + "' || '' }}"
assert workflow.count(conditional_postgis) == 1
assert "image: ${{ matrix.pg_service_image }}" in workflow
assert "name: Postgres Compatibility (${{ matrix.pg_image }})" in workflow
assert "PG_IMAGE: ${{ matrix.pg_image }}" in workflow
for version in ("16-3.4", "17-3.5", "18-3.6"):
    pattern = r'"pg_image":"postgis/postgis:' + re.escape(version) + r'","pg_service_image":"mirror.gcr.io/postgis/postgis:' + re.escape(version) + r'@sha256:[0-9a-f]{64}"'
    assert len(re.findall(pattern, workflow)) == (2 if version == "16-3.4" else 1)
for name in ("ci.yml", "pr-gate.yml", "nightly-slow-tier.yml"):
    content = (ROOT / ".github/workflows" / name).read_text(encoding="utf-8")
    assert "TESTCONTAINERS_RYUK_CONTAINER_IMAGE: '" + RYUK + "'" in content
    assert not re.search(r"TESTCONTAINERS_RYUK_DISABLED:\s*['\"]?true", content)
assert RYUK in SCRIPT.read_text(encoding="utf-8")
python_job = re.split(r"(?m)^  [a-z][a-z0-9-]*:\n", workflow.split("  python-integration-tests:\n", 1)[1], maxsplit=1)[0]
assert "RYUK_CONTAINER_IMAGE: '" + RYUK + "'" in python_job
assert "run: scripts/ci/prepare-testcontainer-images.sh ryuk postgis16" in python_job
assert "if [[ \"${SERVER_SHARD}\" == 'Core and Cloud Contracts '[0-9]* ]]; then\n            images+=(postgis16)" in workflow
assert "prepare-testcontainer-images.sh ryuk postgis18" not in workflow
assert "if [[ \"${SERVER_SHARD}\" == 'Migration Source Imports' || \"${SERVER_SHARD}\" == 'Migration Source Imports '[0-9]* ]]; then\n            images+=(geoserver)" in workflow
datum = (ROOT / "tests/dotnet/Honua.TestKit/DatumGridPostgresFixture.cs").read_text(encoding="utf-8")
assert "WithImage(PostgresFixture.DefaultPinnedImage)" in datum
assert "postgis/postgis:" not in datum
# Single source of truth: Python fixtures and standalone proofs read DefaultImage from PostgresFixture.cs.
for source_path in (
    "tests/python/shared/postgis.py",
    "scripts/ci/previous-image-compat.py",
    "tests/dotnet/Honua.Server.Tests/Features/Alerts/Candidate/prove_isolation.py",
    "tests/dotnet/Honua.Server.Tests/Features/Geoprocessing/Execution/qualify_layer_bounds.py",
):
    source_text = (ROOT / source_path).read_text(encoding="utf-8")
    assert "PostgresFixture.cs" in source_text, f"{source_path} must read PostgresFixture.cs"
    assert not re.search(r"postgis/postgis:\d", source_text), f"{source_path} hardcodes a postgis image tag"
for cs_path in sorted((ROOT / "tests/dotnet").rglob("*.cs")):
    if cs_path.name == "NightlyImageCertificationTests.cs":
        continue
    cs_text = cs_path.read_text(encoding="utf-8")
    assert "postgis/postgis:18-3.6" not in cs_text, f"{cs_path.relative_to(ROOT)} hardcodes postgis/postgis:18-3.6"
geoserver_fixture = (ROOT / "tests/dotnet/Honua.TestKit/GeoServerFixture.cs").read_text(encoding="utf-8")
assert 'private const string GeoServerImage = "docker.osgeo.org/geoserver:2.28.0";' in geoserver_fixture
for block in re.split(r"(?m)^      - ", workflow):
    if not block.startswith("name: Prepare") or "        run: |\n" not in block:
        continue
    shell = block.split("        run: |\n", 1)[1]
    # Only the literal run body belongs to the shell, not the following YAML.
    body = []
    for line in shell.splitlines():
        if line.strip() and not line.startswith("          "):
            break
        body.append(line)
    subprocess.run(["bash", "-n"], input=textwrap.dedent("\n".join(body)), text=True, check=True)
print("PASS: primary services, compatibility labels and pinned enabled cleanup")

MOCK_DOCKER = '''#!/usr/bin/env bash
set -euo pipefail
printf '%s\\n' "$*" >> "$MOCK_LOG"
case "$1" in
  pull)
    count=$(cat "$MOCK_COUNT" 2>/dev/null || echo 0)
    count=$((count + 1)); echo "$count" > "$MOCK_COUNT"
    if [[ "$MOCK_MODE" == timeout_geoserver ]]; then exit 124; fi
    if [[ "$MOCK_MODE" == exhausted ]]; then exit 1; fi
    if [[ "$MOCK_MODE" == retry && "$count" == 1 ]]; then exit 1; fi
    if [[ "$MOCK_MODE" == fallback && "$*" != *docker.io/* ]]; then exit 1; fi
    printf '%s\\n' "${@: -1}" >> "$MOCK_IMAGES"
    ;;
  tag)
    [[ "$MOCK_MODE" != tag_failure ]]
    grep -Fxq -- "$2" "$MOCK_IMAGES"
    printf '%s\\n' "$3" >> "$MOCK_IMAGES"
    ;;
  image)
    if [[ "$3" == "--format" && "$4" == "{{.Id}}" ]]; then
      if [[ "$MOCK_MODE" == cached_geoserver && "$5" == "docker.osgeo.org/geoserver:2.28.0" ]]; then
        printf '%s\\n' "sha256:1482183ea32978078f2a416ae7fc91f2d8387dc9da9e6393c409b750031b24f6"
        exit 0
      fi
      exit 1
    fi
    if [[ "$MOCK_MODE" == inspect_failure && "$3" != *@sha256:* ]]; then exit 1; fi
    grep -Fxq -- "$3" "$MOCK_IMAGES"
    ;;
esac
'''

cases = [
    ("success", ["postgis18", "postgis17", "postgis16", "mysql", "postgres16", "localstack", "geoserver", "ryuk"], 0, 8),
    ("retry", ["mysql"], 0, 2),
    ("retry", ["geoserver"], 0, 2),
    ("cached_geoserver", ["geoserver"], 0, 0),
    ("timeout_geoserver", ["geoserver"], 1, 2),
    ("fallback", ["postgis17", "mysql"], 0, 6),
    ("fallback", ["localstack"], 0, 3),
    ("exhausted", ["mysql"], 1, 4),
    ("exhausted", ["geoserver"], 1, 4),
    ("exhausted", ["ryuk"], 1, 2),
    ("exhausted", ["localstack"], 1, 4),
    ("tag_failure", ["mysql"], 1, 1),
    ("tag_failure", ["geoserver"], 1, 1),
    ("inspect_failure", ["mysql"], 1, 1),
    ("inspect_failure", ["geoserver"], 1, 1),
    ("success", ["mysql", "unknown"], 2, 0),
    ("success", [], 2, 0),
]
with tempfile.TemporaryDirectory(prefix="ci-image-fixtures-") as directory:
    temp = Path(directory)
    for command, source in {
        "docker": MOCK_DOCKER,
        "timeout": '#!/usr/bin/env bash\nprintf "timeout %s\\n" "$*" >> "$MOCK_LOG"\nshift\nexec "$@"\n',
        "sleep": '#!/usr/bin/env bash\nprintf "sleep %s\\n" "$*" >> "$MOCK_LOG"\n',
    }.items():
        path = temp / command
        path.write_text(source, encoding="utf-8")
        path.chmod(0o755)
    for index, (mode, args, expected, pulls) in enumerate(cases):
        log = temp / f"{index}.log"
        env = dict(os.environ, PATH=str(temp) + os.pathsep + os.environ["PATH"],
                   MOCK_MODE=mode, MOCK_LOG=str(log), MOCK_COUNT=str(temp / f"{index}.count"),
                   MOCK_IMAGES=str(temp / f"{index}.images"))
        result = subprocess.run(["bash", str(SCRIPT), *args], env=env, capture_output=True, text=True, timeout=15)
        calls = log.read_text().splitlines() if log.exists() else []
        assert result.returncode == expected, (mode, args, result.returncode, result.stderr)
        requests = [line for line in calls if line.startswith("pull ")]
        assert len(requests) == pulls, (mode, calls)
        assert all("--platform linux/amd64" in line and "@sha256:" in line for line in requests)
        for line in calls:
            if not line.startswith("timeout "):
                continue
            expected_timeout = ("900s" if "docker.osgeo.org/geoserver:" in line
                                else "240s" if "/geoserver:" in line
                                else "300s" if "docker.io/localstack/" in line
                                else "120s" if "/localstack/" in line else "60s")
            assert line.startswith(f"timeout {expected_timeout} docker pull "), (mode, args, line)
        if index == 0:
            assert [line.split()[-1] for line in calls if line.startswith("tag ")] == [
                "postgis/postgis:18-3.6", "postgis/postgis:17-3.5", "postgis/postgis:16-3.4", "mysql:8.0.36",
                "postgres:16-alpine", "localstack/localstack:3.6.0", "docker.osgeo.org/geoserver:2.28.0"]
        print(f"PASS: {mode} {args} (exit {expected}, {pulls} pulls)")
mirror_map = subprocess.run(["bash", str(SCRIPT), "--mirror-map"], capture_output=True, text=True, check=True).stdout
assert mirror_map == ("ghcr.io/honua-io/test-images/geoserver:2.28.0\tdocker.osgeo.org/geoserver:2.28.0\t"
                      "sha256:7b85fe2fd5e6143c93fc2dc71db0a7f07dc966697da78050d327bfef1e05fa2b\n"), mirror_map
mirror_workflow = (ROOT / ".github/workflows/mirror-test-images.yml").read_text(encoding="utf-8")
assert "scripts/ci/prepare-testcontainer-images.sh --mirror-map" in mirror_workflow
gate = (ROOT / ".github/workflows/pr-gate.yml").read_text(encoding="utf-8")
assert gate.count("scripts/ci/prepare-testcontainer-images.sh ryuk geoserver") == 2
slow_tier = (ROOT / ".github/workflows/nightly-slow-tier.yml").read_text(encoding="utf-8")
assert "run: scripts/ci/prepare-testcontainer-images.sh ryuk localstack" in slow_tier
assert "docker pull localstack/" not in slow_tier
assert "image: " + PIN16 in slow_tier
load_soak = (ROOT / ".github/workflows/load-soak-nightly.yml").read_text(encoding="utf-8")
assert "image: " + PIN16 in load_soak
assert "image: postgis/postgis:16-3.4" not in load_soak
assert "run: scripts/ci/prepare-testcontainer-images.sh localstack" in load_soak
multidim = (ROOT / ".github/workflows/multidim-raster-fixture.yml").read_text(encoding="utf-8")
assert "run: scripts/ci/prepare-testcontainer-images.sh postgis16 localstack" in multidim
installer_check = ROOT / "scripts/ci/check-installer-postgres-version.py"
subprocess.run(["python3", str(installer_check)], check=True)
with tempfile.TemporaryDirectory(prefix="ci-installer-pg-") as installer_dir:
    matching = Path(installer_dir) / "match.yaml"
    matching.write_text(
        "Resources:\n  Database:\n    Properties:\n      Engine: postgres\n"
        "      EngineVersion: {Fn::If: [RestoreDatabase, {Ref: 'AWS::NoValue'}, '16.13']}\n",
        encoding="utf-8",
    )
    subprocess.run(["python3", str(installer_check), "--installer-template", str(matching)], check=True)
    mismatched = Path(installer_dir) / "mismatch.yaml"
    mismatched.write_text(
        "Resources:\n  Database:\n    Properties:\n      Engine: postgres\n"
        "      EngineVersion: '17.1'\n",
        encoding="utf-8",
    )
    drift = subprocess.run(
        ["python3", str(installer_check), "--installer-template", str(mismatched)],
        capture_output=True, text=True, check=False,
    )
    assert drift.returncode == 1, f"Expected drift failure, got {drift.returncode}: {drift.stdout}{drift.stderr}"
    assert "17.1" in drift.stderr and "16-3.4" in drift.stderr, drift.stderr
print("PASS: installer postgres version check (match exit 0, mismatch exit 1)")
assert "prepare-testcontainer-images.sh ryuk postgis16" in gate
assert "prepare-testcontainer-images.sh postgis16" in gate
assert "postgis18" not in gate
print("PASS: GeoServer mirror map, mirror workflow and PR Gate preparation")
print("PASS: nightly slow tier, load-soak, and multidim fixture prepare mirrored images")
print(f"Required-image fixtures: {len(cases) + 5} passed, 0 failed")
