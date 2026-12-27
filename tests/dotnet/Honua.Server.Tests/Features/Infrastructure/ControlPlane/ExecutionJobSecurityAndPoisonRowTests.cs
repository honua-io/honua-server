// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class ExecutionJobSecurityAndPoisonRowTests
{
    private const string Token = "4f9c2b7e1d3a5c6b8e0f2a4c6e8b0d2f4a6c8e0b2d4f6a8c0e2b4d6f8a0c2e4b";
    private const string RedemptionCode = "9a1b3c5d7e9f1a3b5c7d9e1f3a5b7c9d1e3f5a7b9c1d3e5f7a9b1c3d5e7f9a1b";

    [UnitTest]
    public void SealAndVerify_CustomCodeOwnerScope_RoundTripsValidScope()
    {
        var secrets = CreateSecrets();
        var job = CreateCustomCodeJob("valid-owner-scope");

        var sealedJob = ExecutionJobSubmitterSeal.Seal(job, secrets);
        sealedJob.Audit.CustomCodeOwnerScopeSeal.Should().StartWith(DataProtectionExecutionJobSecrets.Marker);

        var verified = ExecutionJobSubmitterSeal.Verify(sealedJob, secrets);
        verified.Audit.CustomCodeOwnerScope.Should().BeEquivalentTo(job.Audit.CustomCodeOwnerScope);
        verified.Audit.CustomCodeOwnerScopeSeal.Should().BeNull();
        verified.Audit.UnverifiedCustomCodeOwnerScope.Should().BeNull();
    }

    [UnitTest]
    public void Verify_TamperedCustomCodeOwnerScope_RejectsScopeAndPreservesUnverified()
    {
        var secrets = CreateSecrets();
        var job = CreateCustomCodeJob("tampered-owner-scope");
        var sealedJob = ExecutionJobSubmitterSeal.Seal(job, secrets);

        var escalated = sealedJob with
        {
            Audit = sealedJob.Audit with
            {
                CustomCodeOwnerScope = sealedJob.Audit.CustomCodeOwnerScope! with
                {
                    TenantId = "victim-tenant",
                    Roles = ["admin"],
                },
            },
        };

        var verified = ExecutionJobSubmitterSeal.Verify(escalated, secrets);

        verified.Audit.CustomCodeOwnerScope.Should().BeNull();
        verified.Audit.UnverifiedCustomCodeOwnerScope.Should().BeEquivalentTo(escalated.Audit.CustomCodeOwnerScope);
        verified.Audit.CustomCodeOwnerScopeSeal.Should().Be(sealedJob.Audit.CustomCodeOwnerScopeSeal);
    }

    [UnitTest]
    public void Verify_UnsealedOrTransplantedCustomCodeOwnerScope_IsRejected()
    {
        var secrets = CreateSecrets();
        var jobA = CreateCustomCodeJob("job-a");
        var jobB = CreateCustomCodeJob("job-b");
        var sealedA = ExecutionJobSubmitterSeal.Seal(jobA, secrets);

        var unsealed = jobA with { Audit = jobA.Audit with { CustomCodeOwnerScopeSeal = null } };
        ExecutionJobSubmitterSeal.Verify(unsealed, secrets).Audit.CustomCodeOwnerScope.Should().BeNull();

        var crossJob = jobB with { Audit = sealedA.Audit };
        ExecutionJobSubmitterSeal.Verify(crossJob, secrets).Audit.CustomCodeOwnerScope.Should().BeNull();

        var modifiedSpec = sealedA with { Spec = sealedA.Spec with { WorkloadName = "tampered-workload" } };
        ExecutionJobSubmitterSeal.Verify(modifiedSpec, secrets).Audit.CustomCodeOwnerScope.Should().BeNull();

        var withSubmitter = ExecutionJobSubmitterSeal.Seal(
            jobA with
            {
                Audit = jobA.Audit with
                {
                    SubmitterSecurityContext = new JobSecurityContext("owner-1", "tenant-a", [new JobSecurityClaim("role", "editor")], "role"),
                },
            },
            secrets);
        var transplantedSeal = withSubmitter with
        {
            Audit = withSubmitter.Audit with
            {
                CustomCodeOwnerScopeSeal = withSubmitter.Audit.SubmitterSecurityContextSeal,
            },
        };
        ExecutionJobSubmitterSeal.Verify(transplantedSeal, secrets).Audit.CustomCodeOwnerScope.Should().BeNull();
    }

    [UnitTest]
    public void SealAndVerify_ForeignKeyRingNode_PreservesUnverifiedCustomCodeOwnerScopeOnRewrite()
    {
        var ownerSecrets = CreateSecrets();
        var foreignSecrets = CreateSecrets();
        var job = CreateCustomCodeJob("foreign-ring-owner-scope");

        var sealedByOwner = ExecutionJobSubmitterSeal.Seal(job, ownerSecrets);
        var seenByForeign = ExecutionJobSubmitterSeal.Verify(sealedByOwner, foreignSecrets);
        seenByForeign.Audit.CustomCodeOwnerScope.Should().BeNull();

        var rewrittenByForeign = ExecutionJobSubmitterSeal.Seal(seenByForeign with { CurrentPhase = "rewritten" }, foreignSecrets);
        var readBackByOwner = ExecutionJobSubmitterSeal.Verify(rewrittenByForeign, ownerSecrets);

        readBackByOwner.Audit.CustomCodeOwnerScope.Should().BeEquivalentTo(job.Audit.CustomCodeOwnerScope);
    }

    [UnitTest]
    public void ExecutionJobSecretParameters_BindsCiphertextToOperationAndParameter_WithLegacyV1ReadFallback()
    {
        var secrets = CreateSecrets();
        var jobA = CreateJobWithSecrets("job-secret-a", Token, RedemptionCode);
        var jobB = CreateJobWithSecrets("job-secret-b", Token, RedemptionCode);

        var protectedA = ExecutionJobSecretParameters.Protect(jobA, secrets);
        protectedA.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().StartWith(DataProtectionExecutionJobSecrets.Marker);
        protectedA.Spec.Parameters[ExecutionJobSecretParameters.RedemptionCode].Should().StartWith(DataProtectionExecutionJobSecrets.Marker);

        var roundTripped = ExecutionJobSecretParameters.Unprotect(protectedA, secrets);
        roundTripped.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(Token);
        roundTripped.Spec.Parameters[ExecutionJobSecretParameters.RedemptionCode].Should().Be(RedemptionCode);

        AssertTransplantsRejected(protectedA, jobB, secrets);

        var legacyEncrypted = jobA with
        {
            Spec = jobA.Spec with
            {
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobSecretParameters.JobToken] = secrets.Protect(Token),
                    [ExecutionJobSecretParameters.RedemptionCode] = secrets.Protect(RedemptionCode),
                },
            },
        };
        var legacyRead = ExecutionJobSecretParameters.Unprotect(legacyEncrypted, secrets);
        legacyRead.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(Token);
        legacyRead.Spec.Parameters[ExecutionJobSecretParameters.RedemptionCode].Should().Be(RedemptionCode);
    }

    private static void AssertTransplantsRejected(
        ExecutionJobRecord protectedA,
        ExecutionJobRecord jobB,
        DataProtectionExecutionJobSecrets secrets)
    {
        // Same-row transplant: copying HONUA_JOB_TOKEN ciphertext into HONUA_JOB_REDEMPTION_CODE must fail.
        var keySwapped = protectedA with
        {
            Spec = protectedA.Spec with
            {
                Parameters = new Dictionary<string, string>(protectedA.Spec.Parameters, StringComparer.Ordinal)
                {
                    [ExecutionJobSecretParameters.RedemptionCode] = protectedA.Spec.Parameters[ExecutionJobSecretParameters.JobToken],
                },
            },
        };
        Assert.ThrowsAny<CryptographicException>(() => ExecutionJobSecretParameters.Unprotect(keySwapped, secrets));

        // Cross-row transplant: copying job A's ciphertext onto job B must fail.
        var crossRow = jobB with
        {
            Spec = jobB.Spec with
            {
                Parameters = new Dictionary<string, string>(jobB.Spec.Parameters, StringComparer.Ordinal)
                {
                    [ExecutionJobSecretParameters.JobToken] = protectedA.Spec.Parameters[ExecutionJobSecretParameters.JobToken],
                    [ExecutionJobSecretParameters.RedemptionCode] = protectedA.Spec.Parameters[ExecutionJobSecretParameters.RedemptionCode],
                },
            },
        };
        Assert.ThrowsAny<CryptographicException>(() => ExecutionJobSecretParameters.Unprotect(crossRow, secrets));
    }

    [UnitTest]
    public void ExecutionJobRow_TryDeserializeRecord_ReturnsNullForPoisonRows_WhileDeserializeRecordPreservesCryptoThrow()
    {
        var ownerSecrets = CreateSecrets();
        var foreignSecrets = CreateSecrets();
        var validJob = CreateJobWithSecrets("poison-check", Token, RedemptionCode);
        var protectedRow = ExecutionJobRow.From(validJob, ownerSecrets);

        // Happy path
        var validRaw = new ExecutionJobRow.SerializedExecutionJobRow(validJob.OperationId, protectedRow.RecordJson, nameof(ExecutionJobStatus.Queued));
        var ok = ExecutionJobRow.TryDeserializeRecord(validRaw, ownerSecrets);
        ok.Should().NotBeNull();
        ok!.Value.Status.Should().Be(ExecutionJobStatus.Queued);
        ok.Value.Record.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(Token);

        // Corrupt JSON
        ExecutionJobRow.TryDeserializeRecord(validRaw with { RecordJson = "{not-json" }, ownerSecrets)
            .Should().BeNull();

        // Unreadable / rotated-away secret (CryptographicException)
        ExecutionJobRow.TryDeserializeRecord(validRaw, foreignSecrets)
            .Should().BeNull();
        Assert.ThrowsAny<CryptographicException>(() =>
            ExecutionJobRow.DeserializeRecord(validRaw, foreignSecrets));

        // Plaintext secret in JSON (CryptographicException)
        var plaintextJson = JsonSerializer.Serialize(validJob, ControlPlaneJsonContext.Default.ExecutionJobRecord);
        var plaintextRaw = validRaw with { RecordJson = plaintextJson };
        ExecutionJobRow.TryDeserializeRecord(plaintextRaw, ownerSecrets)
            .Should().BeNull();
        Assert.ThrowsAny<CryptographicException>(() =>
            ExecutionJobRow.DeserializeRecord(plaintextRaw, ownerSecrets));

        // Missing protector (InvalidOperationException)
        ExecutionJobRow.TryDeserializeRecord(validRaw, MissingExecutionJobProtector.Instance)
            .Should().BeNull();

        // Unknown / future status enum value
        ExecutionJobRow.TryDeserializeRecord(validRaw with { StatusText = "FutureStatus" }, ownerSecrets)
            .Should().BeNull();
    }

    [UnitTest]
    public async Task UnservedJobSweepService_PoisonOldestRow_DoesNotHaltSweepForSubsequentUnservedJobs()
    {
        var validJob = CreateQueuedNativeJob("valid-second-job");
        var harness = CreatePoisonSweepHarness("poison-oldest-job", validJob);
        using var sweep = harness.Sweep;

        for (var sighting = 0; sighting < UnservedJobSweepService.RequiredSightings; sighting++)
        {
            await sweep.SweepAsync(CancellationToken.None);
        }

        harness.SavedJob().Should().NotBeNull();
        harness.SavedJob()!.OperationId.Should().Be(validJob.OperationId);
        harness.SavedJob()!.Status.Should().Be(ExecutionJobStatus.Failed);
        await harness.Queue.Received(1).RemoveAsync(validJob.OperationId, Arg.Any<CancellationToken>());
        await harness.TerminalCallback.Received(1).OnTerminalAsync(
            Arg.Is<ExecutionJobRecord>(job => job.OperationId == validJob.OperationId),
            Arg.Any<CancellationToken>());
    }

    private static (
        UnservedJobSweepService Sweep,
        IJobQueue Queue,
        IJobTerminalCallback TerminalCallback,
        Func<ExecutionJobRecord?> SavedJob) CreatePoisonSweepHarness(string poisonId, ExecutionJobRecord validJob)
    {
        var presence = Substitute.For<IJobWorkerPresence>();
        presence.ListUnservedQueuedJobIdsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([poisonId, validJob.OperationId]);

        var jobStore = Substitute.For<IExecutionJobStore>();
        jobStore.GetAsync(poisonId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new CryptographicException("Corrupted secret envelope on oldest unserved job."));
        jobStore.GetAsync(validJob.OperationId, Arg.Any<CancellationToken>()).Returns(validJob);
        ExecutionJobRecord? savedFailed = null;
        jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                savedFailed = call.Arg<ExecutionJobRecord>();
                return true;
            });

        var queue = Substitute.For<IJobQueue>();
        var terminalCallback = Substitute.For<IJobTerminalCallback>();
        var sweep = new UnservedJobSweepService(
            new RuntimeProfileAvailability(),
            new JobExecutionStorage(queue, jobStore),
            new JobExecutionCallbacks([], [terminalCallback]),
            NullLogger<UnservedJobSweepService>.Instance,
            presence);
        return (sweep, queue, terminalCallback, () => savedFailed);
    }

    private static DataProtectionExecutionJobSecrets CreateSecrets()
        => new(new EphemeralDataProtectionProvider());

    private static ExecutionJobRecord CreateCustomCodeJob(string operationId)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "owner-1",
                CustomCodeOwnerScope = new CustomCodeOwnerScope(
                    "owner-1",
                    "tenant-a",
                    ["editor"],
                    ["parcels:read"],
                    [new JobResourceScopeEntry("parcels", "0", JobResourceAccess.Read)]),
            },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "custom-code-tool",
                RuntimeProfile = RuntimeProfiles.GpuPack,
            },
        };
    }

    private static ExecutionJobRecord CreateJobWithSecrets(string operationId, string token, string redemptionCode)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "custom-code-tool",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobSecretParameters.JobToken] = token,
                    [ExecutionJobSecretParameters.RedemptionCode] = redemptionCode,
                    ["env.HONUA_JOB_ID"] = operationId,
                },
            },
        };
    }

    private static ExecutionJobRecord CreateQueuedNativeJob(string operationId)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = LocalBatchComputeBackend.BackendId,
                WorkloadName = "gdal-clip",
                RuntimeProfile = RuntimeProfiles.Native,
            },
        };
    }
}
