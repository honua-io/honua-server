// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using static Honua.Server.Tests.Features.Infrastructure.ControlPlane.PostgresJobQueueTestJobs;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

// A job capability in a stored execution record is protected at rest and readable only by a node
// holding the key ring.
[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class ExecutionJobSecretStorageTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private const string Token = "4f9c2b7e1d3a5c6b8e0f2a4c6e8b0d2f4a6c8e0b2d4f6a8c0e2b4d6f8a0c2e4b";
    private const string RedemptionCode = "9a1b3c5d7e9f1a3b5c7d9e1f3a5b7c9d1e3f5a7b9c1d3e5f7a9b1c3d5e7f9a1b";

    [IntegrationTest]
    public async Task StoredRecord_DoesNotHoldTheJobCapability_AndReadsItBack()
    {
        await using var harness = await PostgresJobSubstrateHarness.CreateAsync(database, nameof(ExecutionJobSecretStorageTests));
        var store = ProtectedStore(harness, new EphemeralDataProtectionProvider());
        var job = WithToken(CreateQueuedJob("protected-token"));

        (await store.TryCreateAsync(job)).Should().BeTrue();

        var stored = await StoredRecordTextAsync(harness, job.OperationId);
        stored.Should().NotContain(Token).And.Contain(DataProtectionExecutionJobSecrets.Marker);
        (await store.GetAsync(job.OperationId))!.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(Token);
    }

    [IntegrationTest]
    public async Task StoredRecord_DoesNotHoldTheRedemptionCode_AndReadsItBack()
    {
        await using var harness = await PostgresJobSubstrateHarness.CreateAsync(database, nameof(ExecutionJobSecretStorageTests));
        var store = ProtectedStore(harness, new EphemeralDataProtectionProvider());
        var job = WithToken(CreateQueuedJob("protected-code"));
        job = job with
        {
            Spec = job.Spec with
            {
                Parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal)
                {
                    [ExecutionJobSecretParameters.RedemptionCode] = RedemptionCode,
                },
            },
        };

        (await store.TryCreateAsync(job)).Should().BeTrue();

        (await StoredRecordTextAsync(harness, job.OperationId)).Should().NotContain(RedemptionCode).And.NotContain(Token);
        var read = (await store.GetAsync(job.OperationId))!.Spec.Parameters;
        read[ExecutionJobSecretParameters.RedemptionCode].Should().Be(RedemptionCode);
        read[ExecutionJobSecretParameters.JobToken].Should().Be(Token);
    }

    [IntegrationTest]
    public async Task WorkerSharingTheKeyRing_ReadsAndReprotectsTheCapability()
    {
        await using var harness = await PostgresJobSubstrateHarness.CreateAsync(database, nameof(ExecutionJobSecretStorageTests));
        var provider = new EphemeralDataProtectionProvider();
        var job = WithToken(CreateQueuedJob("worker-rewrite"));
        (await ProtectedStore(harness, provider).TryCreateAsync(job)).Should().BeTrue();

        var worker = ProtectedStore(harness, provider);
        var seen = (await worker.GetAsync(job.OperationId))!;
        seen.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(Token);
        (await worker.TrySetAsync(seen with { CurrentPhase = "rewritten" })).Should().BeTrue();

        (await StoredRecordTextAsync(harness, job.OperationId)).Should().NotContain(Token);
        (await ProtectedStore(harness, provider).GetAsync(job.OperationId))!
            .Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(Token);
    }

    [IntegrationTest]
    public async Task PlaintextCredentialInStorage_IsRejected()
    {
        await using var harness = await PostgresJobSubstrateHarness.CreateAsync(database, nameof(ExecutionJobSecretStorageTests));
        var store = ProtectedStore(harness, new EphemeralDataProtectionProvider());
        var job = WithToken(CreateQueuedJob("plaintext"));
        (await store.TryCreateAsync(job)).Should().BeTrue();
        await harness.ExecuteAsync(
            $"UPDATE {harness.JobsTable} SET record = jsonb_set(record::jsonb, '{{spec,parameters,env.HONUA_JOB_TOKEN}}', to_jsonb(@plain::text)) WHERE operation_id = @id",
            new NpgsqlParameter("plain", Token), new NpgsqlParameter("id", job.OperationId));

        await Assert.ThrowsAnyAsync<CryptographicException>(() => store.GetAsync(job.OperationId));
    }

    [IntegrationTest]
    public async Task CredentialStartingWithTheEnvelopeMarker_RoundTripsAsPlaintextInput()
    {
        await using var harness = await PostgresJobSubstrateHarness.CreateAsync(database, nameof(ExecutionJobSecretStorageTests));
        var store = ProtectedStore(harness, new EphemeralDataProtectionProvider());
        var credential = DataProtectionExecutionJobSecrets.Marker + Token;
        var job = WithToken(CreateQueuedJob("marker-prefix"), credential);

        (await store.TryCreateAsync(job)).Should().BeTrue();
        (await StoredRecordTextAsync(harness, job.OperationId)).Should().NotContain(Token);
        (await store.GetAsync(job.OperationId))!.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(credential);
    }

    [IntegrationTest]
    public async Task ProtectedValueFromAnotherKeyRing_FailsWithoutLosingTheCredential()
    {
        await using var harness = await PostgresJobSubstrateHarness.CreateAsync(database, nameof(ExecutionJobSecretStorageTests));
        var job = WithToken(CreateQueuedJob("foreign-ring"));
        var owner = ProtectedStore(harness, new EphemeralDataProtectionProvider());
        var foreign = ProtectedStore(harness, new EphemeralDataProtectionProvider());
        (await owner.TryCreateAsync(job)).Should().BeTrue();

        await Assert.ThrowsAnyAsync<CryptographicException>(() => foreign.GetAsync(job.OperationId));
        (await owner.GetAsync(job.OperationId))!.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(Token);
    }

    private static PostgresExecutionJobStore ProtectedStore(PostgresJobSubstrateHarness harness, IDataProtectionProvider provider)
        => new(
            new JobStoreDatabase(harness.DataSource, harness.Schema) { Secrets = new DataProtectionExecutionJobSecrets(provider) },
            Options.Create(new JobStoreOptions()),
            NullLogger<PostgresExecutionJobStore>.Instance);

    private static ExecutionJobRecord WithToken(ExecutionJobRecord job, string token = Token)
        => job with
        {
            Spec = job.Spec with
            {
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExecutionJobSecretParameters.JobToken] = token,
                    ["env.HONUA_JOB_ID"] = job.OperationId,
                },
            },
        };

    private static Task<string?> StoredRecordTextAsync(PostgresJobSubstrateHarness harness, string operationId)
        => harness.ScalarAsync<string>(
            $"SELECT record::text FROM {harness.JobsTable} WHERE operation_id = @id",
            new NpgsqlParameter("id", operationId));
}
