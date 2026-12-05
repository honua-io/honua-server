# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License.
"""Exercise the packaged production image with disposable PostgreSQL and LocalStack KMS."""

from contextlib import contextmanager
import json
import os
import secrets
import sys
import time
from urllib.error import HTTPError

import pytest

from test_compose_manual_rc1_rollback import (
    assert_current_schema,
    assert_revision,
    assert_secret_isolation,
    transfer_database,
    wait_ready_with_diagnostics,
)
from test_compose_release_lifecycle import (
    create_identity_fixture, free_port, request, rpc, run, wait_for_approval, wait_for_proposal,
)
from compose_quickstart import ALL_SECRET_KEYS, parse_environment, read_secret, update_environment
from compose_readiness_diagnostics import format_diagnostics
from lifecycle_human_approval import HumanApprovalClient
from package_quickstart import package

KMS_CONFIGURATION = """\
services:
  kms:
    image: localstack/localstack:3.6.0
    environment:
      SERVICES: kms
    healthcheck:
      test: [CMD-SHELL, awslocal kms list-keys >/dev/null]
      interval: 2s
      timeout: 5s
      retries: 45
"""
KMS_ENVIRONMENT = {
    "AWS_ACCESS_KEY_ID": "test",
    "AWS_SECRET_ACCESS_KEY": "test",
    "AWS_REGION": "us-east-1",
    "AWS_DEFAULT_REGION": "us-east-1",
    "AWS_EC2_METADATA_DISABLED": "true",
    "AWS_ENDPOINT_URL_KMS": "http://kms:4566",
}
KEY_RING_ARN = "Operations__SecretChannel__AwsKmsKeyArn"
CONNECTION_ARN = "Operations__SecretChannel__AwsKmsConnectionKeyArn"
RING_FINGERPRINT = "SELECT md5(string_agg(element, '' ORDER BY key_sequence)) FROM honua.data_protection_keys"
RECOVERY_MARKER = "public.managed_custody_recovery_marker"


def create_test_key(compose, env):
    return run(compose + ["exec", "-T", "kms", "awslocal", "kms", "create-key",
                          "--query", "KeyMetadata.Arn", "--output", "text"], env=env)


def prepare_package(directory, with_operator):
    candidate = os.environ["HONUA_LIFECYCLE_IMAGE"]
    executor = os.environ["HONUA_LIFECYCLE_EXECUTOR_IMAGE"]
    install = directory / "install"
    package(install, dict(server=candidate, executor=executor, worker=candidate), "2026.1-rc.2")
    (install / "kms.yaml").write_text(KMS_CONFIGURATION)
    services = {"honua": {"environment": KMS_ENVIRONMENT}}
    if with_operator:
        services["compose-manager"] = {"environment": KMS_ENVIRONMENT}
    else:
        services["honua"]["restart"] = "no"
    (install / "kms-fixture.json").write_text(json.dumps({"services": services}))
    return install, candidate


def initialize_package(install, project, ports, keys, env):
    port, grpc_port, manager_port = ports
    ring_key, connection_key = keys
    settings = {
        "COMPOSE_PROJECT_NAME": project,
        "HONUA_HTTP_PORT": str(port),
        "HONUA_GRPC_PORT": str(grpc_port),
        "HONUA_MANAGER_PORT": str(manager_port),
        "Operations__SecretChannel__KeyRingProvider": "AwsKms",
        KEY_RING_ARN: ring_key,
        CONNECTION_ARN: connection_key,
    }
    env_file = install / ".env"
    env_file.write_text("".join(f"{key}={value}\n" for key, value in settings.items()))
    run([sys.executable, str(install / "quickstart.py"), "--init-only"], env=env)
    return env_file


@contextmanager
def packaged_deployment(directory, *, with_operator=False):
    install, candidate = prepare_package(directory, with_operator)
    ports = set()
    while len(ports) < 5:
        ports.add(free_port())
    port, grpc_port, manager_port, human_port, identity_port = sorted(ports)
    project = "honua-managed-" + secrets.token_hex(4)
    common = ["docker", "compose", "--project-directory", str(install), "-p", project]
    kms_compose = common + ["-f", str(install / "kms.yaml")]
    env = {key: value for key, value in os.environ.items()
           if key not in ALL_SECRET_KEYS
           and not key.upper().startswith(("AWS_", "COMPOSE_", "HONUA_", "OPERATIONS__"))}
    cleanup = kms_compose
    identity = None
    try:
        run(kms_compose + ["up", "-d", "--wait", "--wait-timeout", "120", "kms"], env=env)
        ring_key, connection_key, wrong_key = [create_test_key(kms_compose, env) for _ in range(3)]
        assert len({ring_key, connection_key, wrong_key}) == 3
        env_file = initialize_package(install, project, (port, grpc_port, manager_port), (ring_key, connection_key), env)
        saved = parse_environment(env_file.read_text().splitlines())
        files = ["kms.yaml", "kms-fixture.json"]
        operator = None
        if with_operator:
            identity, human_base, identity_overlay = create_identity_fixture(install, human_port, identity_port)
            files = saved["COMPOSE_FILE"].split(":") + files + [identity_overlay.name]
            update_environment(env_file, {"COMPOSE_FILE": ":".join(files)})
            saved["COMPOSE_FILE"] = ":".join(files)
            operator = (f"http://127.0.0.1:{manager_port}", human_base, identity.directory / "cert.pem")
            identity.start()
        else:
            files.insert(0, "compose.yaml")
        env.update(saved)
        compose = common.copy()
        for filename in files:
            compose.extend(["-f", str(install / filename)])
        cleanup = compose
        assert_secret_isolation(compose, env, install)
        yield compose, env, install, port, candidate, wrong_key, operator
    finally:
        run(cleanup + ["down", "--volumes", "--remove-orphans"], env=env, check=False)
        if identity:
            identity.close()


def wait_for_wrong_key_exit(compose, env):
    container = run(compose + ["ps", "-aq", "honua"], env=env)
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        state = json.loads(run(["docker", "inspect", "--format", "{{json .State}}", container]))
        if state["Status"] == "exited":
            assert state["ExitCode"] != 0
            logs = run(compose + ["logs", "--no-color", "honua"], env=env)
            assert "Managed-key startup validation could not verify the persisted key ring" in logs
            return
        time.sleep(1)
    raise AssertionError("the production candidate did not exit when its persisted key ring could not be unwrapped")


def test_packaged_production_candidate_recovers_backup_with_original_managed_keys(tmp_path):
    with packaged_deployment(tmp_path) as (compose, env, install, port, candidate, wrong_key, _):
        def sql(statement):
            return run(compose + ["exec", "-T", "postgres", "psql", "-U", "honua", "-d", "honua",
                                  "-tA", "-v", "ON_ERROR_STOP=1", "-c", statement], env=env)

        deployment = (compose, env, install)
        run(compose + ["up", "-d", "honua"], env=env)
        wait_ready_with_diagnostics(port, "fresh managed PostgreSQL installation", deployment)
        assert_revision(compose, env, candidate)
        assert_current_schema(sql)
        original_container = run(compose + ["ps", "-q", "honua"], env=env)
        ring = sql(RING_FINGERPRINT)
        assert len(ring) == 32
        sql(f"CREATE TABLE {RECOVERY_MARKER}(value text); INSERT INTO {RECOVERY_MARKER} VALUES ('backup')")

        run(compose + ["stop", "honua"], env=env)
        backup = transfer_database(compose, env)
        assert backup.startswith(b"PGDMP")
        sql(f"UPDATE {RECOVERY_MARKER} SET value='after-backup'")
        transfer_database(compose, env, backup)
        assert sql(f"SELECT value FROM {RECOVERY_MARKER}") == "backup"
        assert sql(RING_FINGERPRINT) == ring

        restart = compose + ["up", "-d", "--no-deps", "--force-recreate", "honua"]
        wrong_env = dict(env, **{KEY_RING_ARN: wrong_key})
        run(restart, env=wrong_env)
        wait_for_wrong_key_exit(compose, wrong_env)
        assert sql(RING_FINGERPRINT) == ring

        run(restart, env=env)
        wait_ready_with_diagnostics(port, "cold start from restored PostgreSQL", deployment)
        assert run(compose + ["ps", "-q", "honua"], env=env) != original_container
        assert_revision(compose, env, candidate)
        assert_current_schema(sql)
        assert sql(RING_FINGERPRINT) == ring
        assert sql(f"SELECT value FROM {RECOVERY_MARKER}") == "backup"


def launch_default_package(compose, env, install):
    try:
        run([sys.executable, str(install / "quickstart.py")], env=env)
    except AssertionError as error:
        states = run(compose + ["ps", "--all", "--format", "json"], env=env, check=False)
        logs = run(compose + ["logs", "--no-color", "--tail", "80", "compose-manager"], env=env, check=False)
        credentials = [read_secret(install, name) for name in ALL_SECRET_KEYS]
        raise AssertionError(f"default package did not become ready; {format_diagnostics(states, logs, credentials)}") from error


def managed_target(health):
    return next(target for target in health["managedTargets"] if target["targetId"] == "compose-local")


def assert_recovered_manager(call):
    deadline = time.monotonic() + 90
    while True:
        health = call("honua_ops_health", {}, 44)
        target = managed_target(health)
        if target["status"] == "Healthy":
            break
        assert time.monotonic() < deadline, "manager did not observe the recovered serving stack"
        time.sleep(2)
    assert all(service["status"] == "Healthy" for service in target["services"])
    audit = next(check for check in health["health"]["entries"] if check["name"] == "audit-chain-integrity")
    assert audit["status"] == "Healthy"
    findings = call("honua_ops_findings", {"rule": "managed-compose-service-unhealthy"}, 45)
    assert not findings["findings"]


def assert_manager_custody(compose, env, candidate):
    for service, image in (("compose-manager", candidate), ("compose-executor", env["HONUA_EXECUTOR_IMAGE"])):
        container = run(compose + ["ps", "-q", service], env=env)
        assert run(["docker", "inspect", "--format", "{{.Image}}", container]) == image

    def fingerprint(service, database):
        return run(compose + ["exec", "-T", service, "psql", "-U", "honua", "-d", database,
                              "-tA", "-v", "ON_ERROR_STOP=1", "-c", RING_FINGERPRINT], env=env)

    manager = fingerprint("compose-manager-postgres", "honua_manager")
    serving = fingerprint("postgres", "honua")
    assert len(manager) == len(serving) == 32
    assert manager != serving


def test_default_managed_package_restarts_serving_only_after_human_approval(tmp_path):
    with packaged_deployment(tmp_path, with_operator=True) as (compose, env, install, port, candidate, _, operator):
        base, human_base, certificate = operator
        launch_default_package(compose, env, install)
        assert_revision(compose, env, candidate)
        assert_manager_custody(compose, env, candidate)

        key = read_secret(install, "HONUA_MANAGER_ADMIN_PASSWORD")
        proposer, _ = request(base, "/api/v1/admin/api-keys/", key, {"name": "proposer", "permissions": ["admin:*"]})
        proposer_key = proposer["data"]["key"]
        human = HumanApprovalClient.login(human_base, certificate)
        _, session = rpc(base, proposer_key, None, "initialize", {
            "protocolVersion": "2025-03-26", "capabilities": {},
            "clientInfo": {"name": "managed-custody-lifecycle", "version": "1"},
        }, 1)

        def call(name, arguments, ident):
            result, _ = rpc(base, proposer_key, session, "tools/call", {"name": name, "arguments": arguments}, ident)
            assert not result.get("isError"), "MCP tool refused the request"
            return result["structuredContent"]

        run(compose + ["stop", "honua"], env=env)
        health = call("honua_ops_health", {}, 41)
        assert health["overallStatus"] == "Unhealthy"
        target = managed_target(health)
        assert next(service for service in target["services"] if service["name"] == "honua")["status"] == "Unhealthy"
        findings = call("honua_ops_findings", {"rule": "managed-compose-service-unhealthy"}, 42)
        finding = next(item for item in findings["findings"] if item["subject"].get("workloadId") == "honua")
        assert finding["recommendedAction"]["kind"] == "AdminConfigChange"
        assert not finding["recommendedAction"]["autoSafe"]
        proposal = call("honua_propose_finding", {"findingId": finding["id"], "candidateId": "compose-local"}, 43)["proposalId"]
        assert wait_for_approval(base, key, proposal)["actionDiscriminator"] == "compose.restart_service"
        assert run(compose + ["ps", "--status", "running", "-q", "honua"], env=env) == ""
        with pytest.raises(HTTPError) as denied:
            request(base, f"/api/v1/admin/proposals/{proposal}/approve", proposer_key, {})
        assert denied.value.code == 403
        assert run(compose + ["ps", "--status", "running", "-q", "honua"], env=env) == ""

        human.approve(proposal)
        wait_for_proposal(base, key, proposal, "succeeded", proposer_key, session, timeout=180)
        wait_ready_with_diagnostics(port, "human-approved serving restart", (compose, env, install))
        assert_recovered_manager(call)
        assert_revision(compose, env, candidate)
