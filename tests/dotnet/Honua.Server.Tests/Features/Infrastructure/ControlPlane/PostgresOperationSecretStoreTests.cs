// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresOperationSecretStoreTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private const string InstanceId = "opi-1";
    private const string OperationId = "admin.connection.create";
    private const string PrincipalId = "operator";
    private const string TenantId = "public";
    private const string SecretValue = "correct horse battery staple";

    private readonly IDataProtectionProvider _keyRing = new EphemeralDataProtectionProvider();

    [IntegrationTest]
    public async Task Store_PersistsOnlyAProtectedEnvelope()
    {
        await using var harness = await CreateHarnessAsync();

        var reference = Store(harness);

        var stored = await harness.ScalarAsync<string>(
            $"SELECT protected_value FROM {harness.Table("operation_secrets")} WHERE reference_id = @id",
            new NpgsqlParameter("id", reference.ReferenceId));
        stored.Should().NotBeNullOrEmpty().And.NotContain(SecretValue);
    }

    [IntegrationTest]
    public async Task Consume_SixteenConcurrentCallers_ExactlyOneReceivesTheValue()
    {
        await using var harness = await CreateHarnessAsync();
        var reference = Store(harness);

        var consumed = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            harness.CreateSecretStore(_keyRing).Consume(reference, new OperationSecretBinding(InstanceId, OperationId, PrincipalId, TenantId)))));

        consumed.Where(value => value is not null).Should().Equal(SecretValue);
    }

    [IntegrationTheory]
    [InlineData("opi-other", OperationId, PrincipalId, TenantId)]
    [InlineData(InstanceId, "admin.other.operation", PrincipalId, TenantId)]
    [InlineData(InstanceId, OperationId, "another-operator", TenantId)]
    [InlineData(InstanceId, OperationId, PrincipalId, "another-tenant")]
    public async Task Consume_WrongBinding_ReturnsNullAndKeepsTheSecret(
        string instanceId,
        string operationId,
        string principalId,
        string tenantId)
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateSecretStore(_keyRing);
        var reference = Store(harness);

        store.Consume(reference, new OperationSecretBinding(instanceId, operationId, principalId, tenantId)).Should().BeNull();

        store.Consume(reference, new OperationSecretBinding(InstanceId, OperationId, PrincipalId, TenantId)).Should().Be(SecretValue);
    }

    [IntegrationTest]
    public async Task Consume_AfterExpiry_ReturnsNull()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateSecretStore(_keyRing);
        var reference = Store(harness);
        await harness.ExecuteAsync($"UPDATE {harness.Table("operation_secrets")} SET expires_at = now() - interval '1 second'");

        store.Consume(reference, new OperationSecretBinding(InstanceId, OperationId, PrincipalId, TenantId)).Should().BeNull();

        (await store.DeleteExpiredAsync(batchSize: 100, CancellationToken.None)).Should().Be(1);
    }

    [IntegrationTest]
    public async Task Consume_WhenTheKeyIsUnavailable_RollsBackUntilOneCallerSucceeds()
    {
        await using var harness = await CreateHarnessAsync();
        var reference = Store(harness);
        var binding = new OperationSecretBinding(InstanceId, OperationId, PrincipalId, TenantId);
        var unavailable = harness.CreateSecretStore(new EphemeralDataProtectionProvider());

        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            Assert.ThrowsAny<CryptographicException>(() => unavailable.Consume(reference, binding)))));

        var recovered = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            harness.CreateSecretStore(_keyRing).Consume(reference, binding))));
        recovered.Where(value => value is not null).Should().Equal(SecretValue);
    }

    [IntegrationTest]
    public async Task StoreAndConsume_WhenManagedKeyGoesOfflineWithAWarmRing_RejectWritesAndPreserveTheClaim()
    {
        await using var harness = await CreateHarnessAsync();
        var custody = new SwitchableWrappingKey();
        using var ring = new ManagedKeyRingProtection(custody);
        var store = harness.CreateSecretStore(_keyRing, ring);
        var binding = new OperationSecretBinding(InstanceId, OperationId, PrincipalId, TenantId);
        var reference = store.Store(binding, "password", SecretValue);

        custody.Online = false;
        Assert.Throws<CryptographicException>(() => store.Store(binding, "another", SecretValue));
        Assert.Throws<CryptographicException>(() => store.Consume(reference, binding));
        (await harness.ScalarAsync<long>($"SELECT count(*) FROM {harness.Table("operation_secrets")}")).Should().Be(1);

        custody.Online = true;
        store.Consume(reference, binding).Should().Be(SecretValue);
        store.Consume(reference, binding).Should().BeNull();
    }

    [IntegrationTest]
    public async Task ReadAndConsume_SwappedCiphertextFromAnotherRow_ThrowsCryptographicException()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateSecretStore(_keyRing);
        var victimBinding = new OperationSecretBinding("opi-victim", OperationId, "alice", "tenant-a");
        var attackerBinding = new OperationSecretBinding("opi-attacker", OperationId, "bob", "tenant-b");
        var victimRef = store.Store(victimBinding, "password", "victim-secret");
        var attackerRef = store.Store(attackerBinding, "password", "attacker-secret");

        await harness.ExecuteAsync(
            $"""
            UPDATE {harness.Table("operation_secrets")} AS attacker
            SET protected_value = victim.protected_value
            FROM {harness.Table("operation_secrets")} AS victim
            WHERE attacker.reference_id = @attacker_id AND victim.reference_id = @victim_id
            """,
            new NpgsqlParameter("attacker_id", attackerRef.ReferenceId),
            new NpgsqlParameter("victim_id", victimRef.ReferenceId));

        Assert.ThrowsAny<CryptographicException>(() => store.Read(attackerRef, attackerBinding));
        Assert.ThrowsAny<CryptographicException>(() => store.Consume(attackerRef, attackerBinding));
        store.Consume(victimRef, victimBinding).Should().Be("victim-secret");
    }

    [IntegrationTest]
    public async Task Consume_WrongSecretName_ReturnsNullAndKeepsTheSecret()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateSecretStore(_keyRing);
        var binding = new OperationSecretBinding(InstanceId, OperationId, PrincipalId, TenantId);
        var reference = store.Store(binding, "password", SecretValue);
        var wrongName = reference with { Name = "other-secret" };

        store.Consume(wrongName, binding).Should().BeNull();

        store.Consume(reference, binding).Should().Be(SecretValue);
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresOperationSecretStoreTests));

    private OperationSecretReference Store(ControlPlaneStateHarness harness)
        => harness.CreateSecretStore(_keyRing).Store(new OperationSecretBinding(InstanceId, OperationId, PrincipalId, TenantId), "password", SecretValue);
}
