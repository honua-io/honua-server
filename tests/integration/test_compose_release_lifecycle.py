# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License.
"""Test-only rc.2 prior -> candidate -> verified restore -> candidate through product MCP."""
import hashlib
import json
import os
import re
import secrets
import socket
import sys
import subprocess
import tempfile
import shutil
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'scripts/docker'))
from package_quickstart import package
from compose_quickstart import ALL_SECRET_KEYS, initialize, read_secret
from compose_readiness_diagnostics import format_diagnostics
from lifecycle_human_approval import HumanApprovalClient
from lifecycle_identity_provider import IdentityProvider, prepare_identity_files


def run(args, *, env=None, cwd=None, check=True):
    result = subprocess.run(args, env=env, cwd=cwd, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=600)
    if check and result.returncode:
        # Never put credentials, seeds, or command output in CI failure messages.
        raise AssertionError(f"{args[0]} failed with exit code {result.returncode}")
    return result.stdout.strip()


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def request(base, path, key, payload=None, session=None):
    headers = {"X-API-Key": key, "Accept": "application/json, text/event-stream"}
    if session:
        headers["Mcp-Session-Id"] = session
    data = None if payload is None else json.dumps(payload).encode()
    if data is not None:
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(base + path, data=data, headers=headers)
    with urllib.request.urlopen(req, timeout=30) as response:
        raw = response.read().decode()
        if raw.startswith(("event:", "data:")):
            raw = "\n".join(line[5:].strip() for line in raw.splitlines() if line.startswith("data:"))
        return (json.loads(raw) if raw else {}, response.headers.get("Mcp-Session-Id"))


def rpc(base, key, session, method, params, ident):
    result, new_session = request(base, "/mcp", key, {"jsonrpc": "2.0", "id": ident, "method": method, "params": params}, session)
    assert "error" not in result, "MCP request was rejected"
    return result["result"], new_session


# A resource read opens and closes with server notices; the data sits between them.
def resource_data(resource):
    data = [item for item in resource["contents"]
            if item.get("_meta", {}).get("dataTrust") == "untrusted_external_data"]
    assert len(data) == 1, "the resource read must carry exactly one data item"
    return json.loads(data[0]["text"])


def wait_for_proposal(base, key, proposal, expected, proposer_key, session, timeout=1500):
    deadline = time.monotonic() + timeout
    status = resource_status = "not observed"
    while time.monotonic() < deadline:
        detail, _ = request(base, f"/api/v1/admin/proposals/{proposal}", key)
        status = detail["status"].lower()
        resource, _ = rpc(base, proposer_key, session, "resources/read",
                          {"uri": f"honua://proposals/{proposal}"}, 99)
        proposal_resource = resource_data(resource)
        resource_status = proposal_resource["status"].lower()
        if status in ("completed", "succeeded", "failed", "rejected", "cancelled") and status == resource_status:
            actual = "succeeded" if status in ("completed", "succeeded") else "failed"
            reason = detail.get("resolutionReason")
            safe_reason = reason if isinstance(reason, str) and re.fullmatch(r"[a-z0-9-]{1,80}", reason) else "unavailable"
            assert actual == expected, f"unexpected proposal terminal state: {status}; reason: {safe_reason}"
            assert detail.get("resolutionReason") == proposal_resource.get("resolutionReason")
            if status == "failed":
                assert detail.get("resolutionReason"), "failed execution must report its reason"
            return detail
        time.sleep(5)
    raise AssertionError(f"operation did not reach its terminal state (REST={status}, MCP={resource_status})")


def contract_plan(refusal):
    # The executor's contract refusal: "...applied: <script>, <script>. Nothing was migrated ... is <nonce>."
    scripts = re.search(r"applied: (.+?)\. Nothing was migrated", refusal)
    nonce = re.search(r"\(HONUA_APPROVE_CONTRACT_MIGRATIONS\) is ([A-Za-z0-9]+)\.$", refusal)
    assert scripts and nonce, "the contract refusal must name its scripts and nonce"
    return {"scripts": scripts.group(1).split(", "), "nonce": nonce.group(1)}


def propose_listed_contract_plan(call, refusal):
    plan = contract_plan(refusal)
    listed = call("honua_propose_platform_release_convergence", {
        "reason": "candidate convergence with its reviewed contract migrations", "contractApproval": plan}, 21)
    proposal = listed["targets"][0]["proposalId"]
    assert proposal
    return plan, proposal


def assert_preview_lists_plan(preview, plan):
    assert any(plan["nonce"] in line for line in preview["diff"])
    assert any(all(script in line for script in plan["scripts"]) for line in preview["dryRun"])


def wait_until_ready(port, failure, timeout=120):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/healthz/ready", timeout=5) as ready:
                if ready.status == 200:
                    return
        except (urllib.error.URLError, TimeoutError):
            # A restarting dependency can temporarily refuse readiness; the deadline bounds retries.
            pass
        time.sleep(2)
    raise AssertionError(failure)


def wait_for_approval(base, key, proposal, timeout=30):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        detail, _ = request(base, f"/api/v1/admin/proposals/{proposal}", key)
        if detail["status"].lower() == "awaitingapproval":
            return detail
        time.sleep(0.5)
    raise AssertionError("proposal did not enter awaiting approval")


def create_identity_fixture(project_dir, human_port, identity_port):
    identity_dir = project_dir / "identity-fixture"
    identity_dir.mkdir(mode=0o755)
    prepare_identity_files(identity_dir)
    identity = IdentityProvider(identity_dir, f"https://lifecycle-identity:{identity_port}")
    human_base = f"https://localhost:{human_port}"
    overlay = project_dir / "compose.identity-fixture.json"
    overlay.write_text(json.dumps({"services": {"compose-manager": {
        "ports": [f"127.0.0.1:{human_port}:8443"],
        "extra_hosts": ["lifecycle-identity:host-gateway"],
        "volumes": ["./identity-fixture:/identity-fixture:ro"],
        "environment": {
            "Security__DisableHttpsRedirection": "true",
            "Kestrel__Endpoints__Human__Url": "https://+:8443",
            "Kestrel__Endpoints__Human__Protocols": "Http1",
            "Kestrel__Endpoints__Human__Certificate__Path": "/identity-fixture/server.pfx",
            "SSL_CERT_FILE": "/identity-fixture/cert.pem",
            "Public__BaseUrl": human_base,
            "Oidc__Enabled": "true", "Oidc__Generic__Enabled": "true",
            "Oidc__Generic__Authority": identity.issuer,
            "Oidc__Generic__ClientId": "lifecycle-console",
            "Oidc__AllowPrivateNetworkAuthorities": "true",
            "Oidc__AdminAuthCallbackUri": human_base + "/admin/auth/callback"}}}}))
    return identity, human_base, overlay


def default_schema_max():
    # Configured-schema adoption migrations are omitted on a default Database:Schema
    # install, so a default-schema journal never records them.
    manifest = (ROOT / "src/Honua.Server/Startup/ServerCoreSchemaMigrations.cs").read_text()
    pattern = r"Honua\.Server\.Migrations\.(\d+)_AdoptConfigured\w*\.sql"
    skipped = {int(number) for number in re.findall(pattern, manifest)}
    migrations = (ROOT / "src/Honua.Server/Migrations").glob("[0-9]*_*.sql")
    return max({int(path.name.split("_", 1)[0]) for path in migrations} - skipped)


def test_rc2_prior_mcp_convergence_and_verified_rollback(tmp_path):
    candidate = os.environ["HONUA_LIFECYCLE_IMAGE"]
    candidate_schema = default_schema_max()
    assert candidate_schema >= 142
    assert re.fullmatch(r"sha256:[a-f0-9]{64}", candidate)
    # rc.1 predates the secret launcher; its real-image rollback is covered by
    # test_compose_manual_rc1_rollback.py. This private rc.2 fixture stops at 140.
    prior = os.environ["HONUA_LIFECYCLE_PRIOR_IMAGE"]
    assert re.fullmatch(r"sha256:[a-f0-9]{64}", prior)
    prior_id = run(["docker", "image", "inspect", "--format", "{{.Id}}", prior])
    assert prior_id != candidate
    assert run(["docker", "image", "inspect", "--format", '{{index .Config.Labels "org.honua.test-only"}}', prior]) == "true"
    assert run(["docker", "image", "inspect", "--format", '{{index .Config.Labels "org.honua.max-schema"}}', prior]) == "140"
    project = "honua-lifecycle-" + secrets.token_hex(4)
    port, manager_port, human_port, identity_port = (free_port() for _ in range(4))
    project_dir = Path(tempfile.mkdtemp(prefix="honua-lifecycle-"))
    project_dir.chmod(0o755)
    executor = os.environ["HONUA_LIFECYCLE_EXECUTOR_IMAGE"]
    assert run(["docker", "image", "inspect", "--format", '{{index .Config.Labels "honua.runtime.profile"}}', executor]) == "compose-executor"
    # Install the customer package, not a test-owned executor or Compose substitute.
    package(project_dir, dict(server=candidate, executor=executor, worker=candidate), "2026.1-rc.2")
    identity, human_base, overlay = create_identity_fixture(project_dir, human_port, identity_port)
    env = os.environ.copy()
    settings = {"COMPOSE_PROJECT_NAME": project, "HONUA_IMAGE": prior, "HONUA_HTTP_PORT": str(port),
        "HONUA_GRPC_PORT": str(free_port()), "HONUA_MANAGER_PORT": str(manager_port),
        "HONUA_PRIOR_IMAGE": prior, "HONUA_PRIOR_MAX_SCHEMA": "140"}
    (project_dir / ".env").write_text("".join(f"{name}={value}\n" for name, value in settings.items()))
    for name in ALL_SECRET_KEYS:
        env.pop(name, None)
    env.update(initialize(project_dir))
    # Secrets live only in the install's secrets/ files, as an operator would read them.
    key = read_secret(project_dir, "HONUA_MANAGER_ADMIN_PASSWORD")
    postgres = read_secret(project_dir, "HONUA_MANAGER_POSTGRES_PASSWORD")
    keyring = read_secret(project_dir, "HONUA_KEYRING_PASSWORD")
    manager_master = read_secret(project_dir, "HONUA_MANAGER_MASTER_KEY")
    assert not set(ALL_SECRET_KEYS) & set(env), "secrets must not reach Compose as environment"
    compose = ["docker", "compose", "--project-directory", str(project_dir), "-p", project,
        "-f", str(project_dir / "compose.yaml"), "-f", str(project_dir / "compose.executor.yaml"), "-f", str(overlay)]
    def dc(*args, check=True):
        return run(compose + list(args), env=env, cwd=project_dir, check=check)
    def sql(statement):
        return dc("exec", "-T", "postgres", "psql", "-U", "honua", "-d", "honua", "-tA", "-v", "ON_ERROR_STOP=1", "-c", statement)
    def image_id():
        container = dc("ps", "-q", "honua")
        return run(["docker", "inspect", "--format", "{{.Image}}", container])
    def schema():
        return int(sql("SELECT max(substring(scriptname from '([0-9]+)_')::int) FROM public.schema_versions"))
    base = f"http://127.0.0.1:{manager_port}"
    identity.start()
    try:
        try:
            dc("up", "-d", "--wait", "--wait-timeout", "300")
        except AssertionError as error:
            # Only report service state; do not print container environments or logs.
            states = dc("ps", "--all", "--format", "json", check=False)
            # Emit bounded diagnostic lines with every generated secret removed.
            logs = run(compose + ["logs", "--no-color", "--tail", "80", "compose-manager"],
                       env=env, cwd=project_dir, check=False)
            detail = format_diagnostics(states, logs, (key, postgres, keyring, manager_master))
            raise AssertionError(f"Compose startup failed; manager diagnostics: {detail}") from error
        assert image_id() == prior_id and schema() == 140
        # Inspecting the running install must never reveal a credential.
        rendered = dc("config") + dc("config", "--environment")
        assert not [name for name in ALL_SECRET_KEYS if read_secret(project_dir, name) in rendered], \
            "docker compose config printed a secret"
        sql("CREATE TABLE public.rc2_lifecycle_marker (id integer PRIMARY KEY, value text NOT NULL); INSERT INTO public.rc2_lifecycle_marker VALUES (1, 'retained')")
        proposer, _ = request(base, "/api/v1/admin/api-keys/", key, {"name": "proposer", "permissions": ["admin:*"]})
        proposer_key = proposer["data"]["key"]
        human = HumanApprovalClient.login(human_base, identity.directory / "cert.pem")
        _, session = rpc(base, proposer_key, None, "initialize", {"protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": {"name": "lifecycle", "version": "1"}}, 1)
        def call(name, arguments, ident):
            result, _ = rpc(base, proposer_key, session, "tools/call", {"name": name, "arguments": arguments}, ident)
            assert not result.get("isError"), "MCP tool refused the request"
            return result["structuredContent"]
        def assert_live_revision(expected_id, expected_skew):
            status = call("honua_platform_release_status", {}, 40)
            serving = next(target for target in status["serving"] if target["id"] == "compose-local")
            assert serving["observedImageId"] == expected_id
            assert serving["serverVersion"]
            assert serving["skewed"] == expected_skew
            assert status["isCoVersioned"] != expected_skew
            preflight, _ = request(base, "/api/v1/admin/deploy/preflight?includeDiagnostics=true", proposer_key)
            http_release = preflight["platformRelease"]
            http_serving = next(target for target in http_release["serving"] if target["id"] == "compose-local")
            assert http_release["isCoVersioned"] == status["isCoVersioned"]
            assert http_serving["observedImageId"] == serving["observedImageId"]
            assert http_serving["serverVersion"] == serving["serverVersion"]
            assert http_serving["skewed"] == serving["skewed"]

        assert_live_revision(prior_id, True)
        failed = call("honua_propose_platform_release_convergence", {
            "reason": "convergence failure regression", "idempotencyKey": "failed-convergence"}, 20)
        failed_proposal = failed["targets"][0]["proposalId"]
        assert failed_proposal
        wait_for_approval(base, key, failed_proposal)
        # The stable manager keeps its own database; only the serving stack loses PostgreSQL.
        dc("stop", "postgres")
        human.approve(failed_proposal)
        wait_for_proposal(base, key, failed_proposal, "failed", proposer_key, session)
        dc("start", "postgres")
        wait_until_ready(port, "serving stack did not recover after PostgreSQL restarted")
        convergence = call("honua_propose_platform_release_convergence", {
            "reason": "candidate convergence after failed operation"}, 2)
        proposal = convergence["targets"][0]["proposalId"]
        assert proposal
        wait_for_approval(base, key, proposal)
        assert image_id() == prior_id and schema() == 140
        try:
            request(base, f"/api/v1/admin/proposals/{proposal}/approve", proposer_key, {})
            raise AssertionError("API-key approval succeeded")
        except urllib.error.HTTPError as error:
            assert error.code == 403
        detail, _ = request(base, f"/api/v1/admin/proposals/{proposal}", key)
        assert detail["status"].lower() == "awaitingapproval"
        human.approve(proposal)
        # The candidate carries a reviewed contract migration this proposal does not list, so the
        # executor refuses, applies nothing and leaves the prior serving.
        refused = wait_for_proposal(base, key, proposal, "failed", proposer_key, session)
        assert refused["resolutionReason"] == "contract-approval-required"
        assert image_id() == prior_id and schema() == 140
        assert sql("SELECT value FROM public.rc2_lifecycle_marker WHERE id=1") == "retained"
        wait_until_ready(port, "prior did not keep serving after the contract refusal")
        assert_live_revision(prior_id, True)
        refused_backups = set((project_dir / "backups").glob("backup-*/manifest.json"))
        # A proposal that lists the refused scripts and nonce is approved once and applies exactly them.
        refusal, _ = request(base, f"/api/v1/admin/deploy/operations/{refused['executionOperationId']}", key)
        plan, proposal = propose_listed_contract_plan(call, refusal["currentPhase"])
        assert_preview_lists_plan(wait_for_approval(base, key, proposal), plan)
        human.approve(proposal)
        first_convergence = wait_for_proposal(base, key, proposal, "succeeded", proposer_key, session)
        assert image_id() == candidate and schema() == candidate_schema
        assert_live_revision(candidate, False)
        assert sql("SELECT count(*) FROM public.schema_versions WHERE scriptname LIKE '%142_CreateAiFinancialAccounting.sql'") == "1"
        assert sql("SELECT value FROM public.rc2_lifecycle_marker WHERE id=1") == "retained"
        assert sql("SELECT to_regclass('honua.ai_financial_invocations') IS NOT NULL") == "t"
        sql("UPDATE public.rc2_lifecycle_marker SET value='changed-after-upgrade' WHERE id=1")
        manifests = [path for path in (project_dir / "backups").glob("backup-*/manifest.json") if path not in refused_backups]
        assert len(manifests) == 1
        backup = json.loads(manifests[0].read_text())
        assert backup["image"] == prior_id and backup["schemaVersion"] == 140
        with (manifests[0].parent / "database.dump").open("rb") as dump:
            assert hashlib.file_digest(dump, "sha256").hexdigest() == backup["sha256"]
        # A wrong backup must be rejected while migration 142 is still applied,
        # before any prior image can be started against the incompatible schema.
        wrong = call("honua_propose_rollback", {"targetId": "compose-local", "toRevision": prior_id,
            "backupId": "backup-" + "0" * 32, "idempotencyKey": "wrong-backup"}, 3)
        if wrong.get("proposalId"):
            wait_for_approval(base, key, wrong["proposalId"])
            human.approve(wrong['proposalId'])
            wait_for_proposal(base, key, wrong["proposalId"], "failed", proposer_key, session)
        else:
            assert wrong.get("outcome", "").lower() in ("blocked", "rejected", "failed")
        assert image_id() == candidate and schema() == candidate_schema
        assert sql("SELECT value FROM public.rc2_lifecycle_marker WHERE id=1") == "changed-after-upgrade"
        rollback = call("honua_propose_rollback", {"targetId": "compose-local",
            "idempotencyKey": "verified-backup"}, 4)
        assert rollback["proposalId"]
        preview = wait_for_approval(base, key, rollback["proposalId"])
        assert any(prior_id in line for line in preview["diff"])
        assert any(backup["backupId"] in line for line in preview["diff"])
        assert any(backup["backupId"] in line for line in preview["dryRun"])
        assert image_id() == candidate and schema() == candidate_schema
        human.approve(rollback['proposalId'])
        restored = wait_for_proposal(base, key, rollback["proposalId"], "succeeded", proposer_key, session)
        assert image_id() == prior_id and schema() == 140
        assert sql("SELECT value FROM public.rc2_lifecycle_marker WHERE id=1") == "retained"
        assert sql("SELECT to_regclass('honua.ai_financial_invocations') IS NULL") == "t"
        assert sql("SELECT PostGIS_Version()")
        assert_live_revision(prior_id, True)
        # Fault injection stops only services in this disposable install. The product
        # must find and restart each one through MCP and an interactive human approval.
        for service_name in ("honua", "postgres", "honua"):
            dc("stop", service_name)
            health = call("honua_ops_health", {}, 41)
            managed = next(target for target in health["managedTargets"] if target["targetId"] == "compose-local")
            assert next(service for service in managed["services"] if service["name"] == service_name)["status"] == "Unhealthy"
            assert health["overallStatus"] == "Unhealthy"
            findings = call("honua_ops_findings", {"rule": "managed-compose-service-unhealthy"}, 42)
            finding = next((item for item in findings["findings"] if item["subject"].get("workloadId") == service_name), None)
            assert finding is not None, json.dumps({
                "stoppedService": service_name,
                "services": [{"name": entry["name"], "status": entry["status"]} for entry in managed["services"]],
                "findings": [{"rule": entry["rule"], "subject": entry["subject"]} for entry in findings["findings"]],
                "sources": [{name: source.get(name) for name in ("sourceId", "completeness", "reasonCodes")}
                            for source in findings.get("evidencePosture", {}).get("sources", [])],
            })
            assert finding["recommendedAction"]["kind"] == "AdminConfigChange"
            assert not finding["recommendedAction"]["autoSafe"]
            proposed = call("honua_propose_finding", {"findingId": finding["id"], "candidateId": "compose-local"}, 43)
            remediation = proposed["proposalId"]
            assert remediation
            detail = wait_for_approval(base, key, remediation)
            assert detail["status"].lower() == "awaitingapproval"
            assert detail["actionDiscriminator"] == "compose.restart_service"
            # A proposal or an API-key approval attempt must leave the service stopped.
            assert dc("ps", "--status", "running", "-q", service_name) == ""
            try:
                request(base, f"/api/v1/admin/proposals/{remediation}/approve", proposer_key, {})
                raise AssertionError("API-key approval succeeded")
            except urllib.error.HTTPError as error:
                assert error.code == 403
            assert dc("ps", "--status", "running", "-q", service_name) == ""
            human.approve(remediation)
            wait_for_proposal(base, key, remediation, "succeeded", proposer_key, session, timeout=180)
            deadline = time.monotonic() + 90
            while True:
                health = call("honua_ops_health", {}, 44)
                managed = next(target for target in health["managedTargets"] if target["targetId"] == "compose-local")
                if managed["status"] == "Healthy":
                    break
                assert time.monotonic() < deadline, "managed stack did not recover"
                time.sleep(2)
            assert all(service["status"] == "Healthy" for service in managed["services"])
            audit = next(entry for entry in health["health"]["entries"] if entry["name"] == "audit-chain-integrity")
            assert audit["status"] == "Healthy", "locally configured audit verification must remain healthy"
            findings = call("honua_ops_findings", {"rule": "managed-compose-service-unhealthy"}, 45)
            assert not findings["findings"]
        assert_live_revision(prior_id, True)
        # Closing a client early must not terminate the listener or block later requests.
        disconnect = "import socket; s=socket.socket(socket.AF_UNIX); s.connect('/sock/executor.sock'); s.sendall(b'{\"op\":\"status\"}\\n'); s.close()"
        run(["docker", "run", "--rm", "-v", project + "_compose-executor-socket:/sock", "python:3.12-alpine", "python", "-c", disconnect])
        # Send an out-of-scope field to the sidecar's actual socket.
        socket_test = "import socket; s=socket.socket(socket.AF_UNIX); s.connect('/sock/executor.sock'); s.sendall(b'{\"op\":\"status\",\"project\":\"other\"}\\n'); print(s.recv(65536).decode())"
        rejected = run(["docker", "run", "--rm", "-v", project + "_compose-executor-socket:/sock", "python:3.12-alpine", "python", "-c", socket_test])
        scope = json.loads(rejected)
        assert not scope["ok"] and scope["code"] == "compose-scope-violation"
        assert image_id() == prior_id and schema() == 140
        sql("UPDATE public.rc2_lifecycle_marker SET value='after-first-rollback' WHERE id=1")
        # The restore put the contract migrations back in the pending plan, so the proposal lists them again.
        reconvergence = call("honua_propose_platform_release_convergence", {
            "reason": "candidate convergence after verified rollback", "contractApproval": plan}, 5)
        next_target = reconvergence["targets"][0]
        next_proposal = next_target.get("proposalId")
        assert next_proposal, f"re-convergence did not produce a proposal: {next_target.get('outcome')}"
        assert next_proposal != proposal
        wait_for_approval(base, key, next_proposal)
        human.approve(next_proposal)
        try:
            converged_again = wait_for_proposal(base, key, next_proposal, "succeeded", proposer_key, session)
        except AssertionError as error:
            detail, _ = request(base, f"/api/v1/admin/proposals/{next_proposal}", key)
            restore_id = detail.get("executionOperationId", "")
            diagnostics = []
            if re.fullmatch(r"restore-[a-f0-9]{32}", restore_id):
                child_id = f"deploy-{restore_id}-{hashlib.sha256(restore_id.encode()).hexdigest()[:12]}"
                for operation_id in (restore_id, child_id):
                    try:
                        operation, _ = request(base, f"/api/v1/admin/deploy/operations/{operation_id}", key)
                        diagnostics.append({name: operation.get(name) for name in
                                            ("operationId", "kind", "status", "currentPhase", "errorMessage")})
                    except (urllib.error.URLError, ValueError):
                        diagnostics.append({"operationId": operation_id, "status": "unavailable"})
            checkpoint = {}
            if re.fullmatch(r"restore-[a-f0-9]{32}", restore_id):
                raw_checkpoint = dc("exec", "-T", "compose-manager-postgres", "psql", "-U", "honua", "-d", "honua_manager",
                                    "-tA", "-c", f"SELECT record FROM honua.workflow_operations WHERE operation_id = '{restore_id}'",
                                    check=False)
                try:
                    saved = json.loads(raw_checkpoint)
                    saved_context = saved.get("preMigrationRestore") or {}
                    checkpoint = {name: saved_context.get(name) for name in ("phase", "deployOperationId", "expectedSchema")}
                except (ValueError, TypeError):
                    checkpoint = {"status": "unavailable"}
            audit_path = project_dir / "backups" / "audit.jsonl"
            audit = []
            if audit_path.exists():
                for line in audit_path.read_text().splitlines()[-12:]:
                    try:
                        entry = json.loads(line)
                        audit.append({name: entry.get(name) for name in ("op", "requestId", "backupId", "ok", "code", "schemaVersion")})
                    except ValueError:
                        continue
            executor_log = dc("logs", "--no-color", "--tail", "100", "compose-executor", check=False)
            executor_codes = re.findall(r"\b[a-z][a-z0-9-]*(?:-failed|-incomplete|-unrecorded)\b", executor_log)
            raise AssertionError(f"{error}; workflow: {diagnostics}; restore checkpoint: {checkpoint}; "
                                 f"executor audit: {audit}; executor log codes: {executor_codes[-12:]}") from error
        restore_ids = {detail["executionOperationId"] for detail in (first_convergence, restored, converged_again)}
        assert len(restore_ids) == 3 and all(ident.startswith("restore-") for ident in restore_ids)
        assert image_id() == candidate and schema() == candidate_schema
        assert_live_revision(candidate, False)
        assert sql("SELECT value FROM public.rc2_lifecycle_marker WHERE id=1") == "after-first-rollback"
        assert sql("SELECT to_regclass('honua.ai_financial_invocations') IS NOT NULL") == "t"
        new_manifests = [path for path in (project_dir / "backups").glob("backup-*/manifest.json") if path not in refused_backups]
        assert len(new_manifests) == 2
        new_backup = next(json.loads(path.read_text()) for path in new_manifests if path != manifests[0])
        assert new_backup["backupId"] != backup["backupId"]
        assert new_backup["image"] == prior_id and new_backup["schemaVersion"] == 140
        with urllib.request.urlopen(f"http://127.0.0.1:{port}/healthz/ready", timeout=10) as ready:
            assert ready.status == 200
        sql("UPDATE public.rc2_lifecycle_marker SET value='changed-after-second-upgrade' WHERE id=1")
        second_rollback = call("honua_propose_rollback", {"targetId": "compose-local",
            "backupId": new_backup["backupId"], "idempotencyKey": "second-verified-backup"}, 6)
        assert second_rollback["proposalId"] != rollback["proposalId"]
        preview = wait_for_approval(base, key, second_rollback["proposalId"])
        assert any(new_backup["backupId"] in line for line in preview["diff"])
        human.approve(second_rollback['proposalId'])
        restored_again = wait_for_proposal(base, key, second_rollback["proposalId"], "succeeded", proposer_key, session)
        assert restored_again["executionOperationId"] not in restore_ids
        assert image_id() == prior_id and schema() == 140
        assert_live_revision(prior_id, True)
        assert sql("SELECT value FROM public.rc2_lifecycle_marker WHERE id=1") == "after-first-rollback"
        assert sql("SELECT to_regclass('honua.ai_financial_invocations') IS NULL") == "t"
    finally:
        identity.close()
        dc("down", "-v", "--remove-orphans", check=False)
        run(["docker", "run", "--rm", "-v", f"{project_dir}:{project_dir}", "debian:13-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0", "chown", "-R", f"{os.getuid()}:{os.getgid()}", str(project_dir)], check=False)
        shutil.rmtree(project_dir, ignore_errors=True)
