# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Exercise the disposable managed keys used by candidate and nightly Production boots."""

from __future__ import annotations

import os
import subprocess
from pathlib import Path

import pytest
import yaml

ROOT = Path(__file__).parents[3]
HELPER = ROOT / "scripts/ci/start-test-kms.sh"


def test_capacity_candidate_boots_in_production_on_the_run_owned_kms_network():
    compose = yaml.safe_load((ROOT / "docker/compose/docker-compose.soak.yml").read_text())
    server = compose["services"]["honua"]
    assert server["environment"]["ASPNETCORE_ENVIRONMENT"] == "Production"
    assert server["env_file"][0].startswith("${SOAK_KMS_ENV_FILE:?")
    assert "kms" in server["networks"] and compose["networks"]["kms"]["external"] is True

    workflow = yaml.safe_load((ROOT / ".github/workflows/capacity-soak-candidate.yml").read_text())
    steps = workflow["jobs"]["soak"]["steps"]
    provision = next(i for i, s in enumerate(steps) if "start-test-kms.sh" in s.get("run", ""))
    startup = next(i for i, s in enumerate(steps) if s.get("id") == "substrate")
    cleanup = next(i for i, s in enumerate(steps) if 'docker network rm "$SOAK_KMS_NETWORK_ID"' in s.get("run", ""))
    assert provision < startup < cleanup
    assert 'docker rm -f "$SOAK_KMS_CONTAINER"' in steps[cleanup]["run"]
    assert steps[cleanup]["if"] == "always()"


@pytest.fixture
def kms_run(tmp_path: Path):
    # Substitute the Docker CLI, exercising the real provisioning and ownership logic.
    docker = tmp_path / "docker"
    docker.write_text("""#!/bin/bash
set -eu
echo "$*" >> "$LOG"
case "$1" in
  run) [[ ${FAIL:-} != collision ]]; echo owned-id ;;
  exec)
    if [[ $5 == create-key ]]; then
      count=$(wc -l < "$COUNT")
      echo key >> "$COUNT"
      [[ ${FAIL:-} != second || $count == 0 ]] || exit 1
      if [[ ${FAIL:-} == duplicate ]]; then count=0; fi
      if [[ ${FAIL:-} == malformed ]]; then echo 'arn:aws:kms:us-east-1:000000000000:key/'; exit 0; fi
      echo "arn:aws:kms:${!#}:000000000000:key/11111111-1111-4111-8111-11111111111$count"
    fi ;;
  port) echo 127.0.0.1:45999 ;;
  rm) true ;;
  *) exit 2 ;;
esac
""")
    docker.chmod(0o755)
    log, count = tmp_path / "log", tmp_path / "count"
    count.touch()

    def run(*args, fail=""):
        result = subprocess.run([str(HELPER), "test-kms", *args], capture_output=True, text=True,
                                env={**os.environ, "PATH": f"{tmp_path}:{os.environ['PATH']}",
                                     "LOG": str(log), "COUNT": str(count), "FAIL": fail})
        return result, log.read_text().splitlines()

    return run


@pytest.mark.parametrize(("network", "endpoint"), [((), "127.0.0.1:45999"), (("test-net",), "test-kms:4566")])
def test_provisioner_creates_separate_symmetric_keys_and_exposes_the_correct_endpoint(kms_run, network, endpoint):
    result, calls = kms_run(*network)
    assert result.returncode == 0, result.stderr
    env = dict(line.split("=", 1) for line in result.stdout.splitlines())
    assert env["AWS_ENDPOINT_URL_KMS"] == f"http://{endpoint}"
    assert env["Operations__SecretChannel__KeyRingProvider"] == "AwsKms"
    assert env["Operations__SecretChannel__AwsKmsKeyArn"] != env["Operations__SecretChannel__AwsKmsConnectionKeyArn"]
    assert sum("create-key --key-spec SYMMETRIC_DEFAULT --key-usage ENCRYPT_DECRYPT" in call for call in calls) == 2
    assert ("--network test-net" if network else "-p 127.0.0.1::4566") in calls[0]


def test_projected_identity_provisioner_supplies_regional_keys_without_ambient_credentials(kms_run):
    result, calls = kms_run("test-net", "--web-identity")
    assert result.returncode == 0, result.stderr
    env = dict(line.split("=", 1) for line in result.stdout.splitlines())
    assert env["AWS_ENDPOINT_URL_STS"] == env["AWS_ENDPOINT_URL_KMS"] == "http://test-kms:4566"
    assert env["AWS_ROLE_ARN"] and env["AWS_WEB_IDENTITY_TOKEN_FILE"].startswith("/")
    assert {"AWS_REGION", "AWS_DEFAULT_REGION", "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY"}.isdisjoint(env)
    assert ":kms:us-west-2:" in env["Operations__SecretChannel__AwsKmsKeyArn"]
    assert ":kms:us-west-2:" in env["Operations__SecretChannel__AwsKmsConnectionKeyArn"]
    assert "SERVICES=kms,sts" in calls[0]


@pytest.mark.parametrize("failure", ["collision", "duplicate", "malformed", "second"])
def test_provisioning_failure_emits_no_configuration_and_only_removes_owned_resources(kms_run, failure):
    result, calls = kms_run(fail=failure)
    assert result.returncode != 0 and result.stdout == ""
    assert ("rm -f owned-id" in calls) == (failure != "collision")


def test_provisioner_writes_owned_container_id_for_caller_cleanup(kms_run, tmp_path, monkeypatch):
    id_file = tmp_path / "owned-container"
    monkeypatch.setenv("HONUA_TEST_KMS_ID_FILE", str(id_file))
    result, _ = kms_run()
    assert result.returncode == 0, result.stderr
    assert id_file.read_text().splitlines() == ["owned-id"]
