#!/usr/bin/env python3
"""Cheap fail-closed fixtures; no Docker or server build required."""
import importlib.util
from pathlib import Path
from subprocess import CompletedProcess
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("refusal", Path(__file__).resolve().parents[1] / "verify-native-migration-refusal.py")
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
assert "CREATE TABLE IF NOT EXISTS honua.attachments" in module.SEED
assert "Honua.Server.Migrations.002_CreateAttachmentsTable.sql" in module.SEED
assert module.LOCALSTACK_TOKEN.count(".") == 2 and module.LOCALSTACK_TOKEN.endswith(".")
positive = module.REFUSAL + " " + module.CONTRACT
module.validate(1, positive, [], False)
for code, logs, dumps, oom in (
    (139, positive, [], False), (1, "unrelated startup error", [], False),
    (1, module.REFUSAL, [], False), (1, positive, ["/tmp/core.123"], False),
    (1, positive, [], True), (0, positive, [], False),
    (1, positive + " Now listening on: http://localhost", [], False),
    (1, positive + " Unhandled exception.", [], False),
    (1, positive + ' {"@l":"Fatal","EventKind":"server.unhandled_error"}', [], False),
):
    try:
        module.validate(code, logs, dumps, oom)
    except ValueError:
        pass
    else:
        raise AssertionError((code, logs, dumps, oom))
for path in ("/app/core", "/tmp/core.123", "/tmp/crash.dmp", "/tmp/crash.mdmp", "/tmp/crash.core"):
    assert module.is_dump(path), path
assert not module.is_dump("/app/Honua.Core.dll")
kms_environment = (
    "AWS_ROLE_ARN=arn:aws:iam::000000000000:role/honua-refusal",
    "AWS_WEB_IDENTITY_TOKEN_FILE=/tmp/honua-refusal.jwt",
    "AWS_EC2_METADATA_DISABLED=true",
    "AWS_ENDPOINT_URL_STS=http://honua-refusal-kms-test:4566",
    "AWS_ENDPOINT_URL_KMS=http://honua-refusal-kms-test:4566",
    "Operations__SecretChannel__KeyRingProvider=AwsKms",
    "Operations__SecretChannel__AwsKmsKeyArn="
    "arn:aws:kms:us-west-2:000000000000:key/11111111-1111-4111-8111-111111111111",
    "Operations__SecretChannel__AwsKmsConnectionKeyArn="
    "arn:aws:kms:us-west-2:000000000000:key/22222222-2222-4222-8222-222222222222",
)
with patch.object(module.subprocess, "run", return_value=CompletedProcess([], 0, "\n".join(kms_environment))) as start:
    args = module.kms_docker_args("honua-refusal-kms-test", "honua-refusal-net-test")
assert args[::2] == ["--env"] * len(kms_environment)
assert args[1::2] == list(kms_environment)
assert start.call_args.args[0][1:] == [
    str(Path(module.__file__).with_name("start-test-kms.sh")),
    "honua-refusal-kms-test",
    "honua-refusal-net-test",
    "--web-identity",
]
assert start.call_args.kwargs["check"] is True
for invalid in (kms_environment + ("AWS_ACCESS_KEY_ID=test",), kms_environment + ("AWS_REGION=us-east-1",),
                tuple(value for value in kms_environment if not value.startswith("AWS_WEB_IDENTITY_TOKEN_FILE="))):
    with patch.object(module.subprocess, "run", return_value=CompletedProcess([], 0, "\n".join(invalid))):
        try:
            module.kms_docker_args("honua-refusal-kms-test", "honua-refusal-net-test")
        except ValueError:
            pass
        else:
            raise AssertionError("missing projected identity or alternate credentials were accepted")
success = "AWS sts.AssumeRoleWithWebIdentity => 200\nAWS kms.Encrypt => 200\nAWS kms.Decrypt => 200"
assert module.projected_identity_observed(success)
for logs in (success.replace("=> 200", "=> 403", 1), success.replace("sts.AssumeRoleWithWebIdentity", "sts.GetCallerIdentity"),
             success.replace("kms.Decrypt", "kms.ListKeys"), success.replace("kms.Encrypt", "kms.CreateKey")):
    assert not module.projected_identity_observed(logs), logs
print("native migration refusal fixtures passed")
