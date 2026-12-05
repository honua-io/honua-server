// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Xml.Linq;
using FluentAssertions;
using Honua.ControlPlane.Security;
using Honua.Server.Features.Operations;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresDataProtectionKeyRepositoryTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    [IntegrationTest]
    public async Task Restore_WithManagedCustody_OpensOnColdBootAndRefusesWrongKeyWithoutWriting()
    {
        await using var original = await CreateHarnessAsync();
        await using var restored = await CreateHarnessAsync();
        var key = RandomNumberGenerator.GetBytes(32);
        string payload;
        using (var firstNode = BuildManagedNode(original, new FakeWrappingKey(key)))
        {
            payload = firstNode.GetDataProtector("two-node").Protect("shared secret");
        }

        var sourceRows = original.CreateKeyRepository().GetAllElements();
        var restoredRepository = restored.CreateKeyRepository();
        foreach (var element in sourceRows)
        {
            restoredRepository.StoreElement(element, (string?)element.Attribute("id") ?? "restored");
        }

        using (var recoveredNode = BuildManagedNode(restored, new FakeWrappingKey(key)))
        {
            await ManagedKeyRingProtection.ValidateAsync(restoredRepository.GetAllElements(),
                recoveredNode.GetRequiredService<ManagedKeyRingProtection>());
            recoveredNode.GetDataProtector("two-node").Unprotect(payload).Should().Be("shared secret");
        }

        using var wrongNode = BuildManagedNode(restored, new FakeWrappingKey(RandomNumberGenerator.GetBytes(32)));
        var validateWrongKey = () => ManagedKeyRingProtection.ValidateAsync(restoredRepository.GetAllElements(),
            wrongNode.GetRequiredService<ManagedKeyRingProtection>());
        await validateWrongKey.Should().ThrowAsync<CryptographicException>();
        restoredRepository.GetAllElements().Should().BeEquivalentTo(sourceRows);
    }

    [Fact]
    public async Task DecryptConnectionString_WithAnotherConnectionId_Throws()
    {
        var connectionId = Guid.NewGuid();
        var credentialsKey = RandomNumberGenerator.GetBytes(32);
        using var credentials = new ManagedConnectionEncryptionService(new FakeWrappingKey(credentialsKey));
        var encrypted = await credentials.EncryptConnectionStringAsync(connectionId, "Password=restored");

        using var recoveredCredentials = new ManagedConnectionEncryptionService(new FakeWrappingKey(credentialsKey));
        var version = await recoveredCredentials.GetCurrentKeyVersionAsync();
        (await recoveredCredentials.DecryptConnectionStringAsync(connectionId, encrypted, version)).Should().Be("Password=restored");
        var swappedCredentials = () => recoveredCredentials.DecryptConnectionStringAsync(Guid.NewGuid(), encrypted, version);
        await swappedCredentials.Should().ThrowAsync<CryptographicException>();
    }

    [IntegrationTest]
    public async Task Protect_OnOneProvider_UnprotectsOnASecondProviderOverTheSameTable()
    {
        await using var harness = await CreateHarnessAsync();
        using var firstNode = BuildNode(harness);
        var protectedPayload = firstNode.GetDataProtector("two-node").Protect("shared secret");

        using var secondNode = BuildNode(harness);

        secondNode.GetDataProtector("two-node").Unprotect(protectedPayload).Should().Be("shared secret");
        harness.CreateKeyRepository().GetAllElements().Should().ContainSingle(element => element.Name == "key");
    }

    [IntegrationTest]
    public async Task EnsureAllElementsAreProtected_PlaintextKey_Throws()
    {
        await using var harness = await CreateHarnessAsync();
        var repository = harness.CreateKeyRepository();
        repository.StoreElement(
            XElement.Parse("<key id=\"plain\"><descriptor><descriptor><masterKey><value>AAAA</value></masterKey></descriptor></descriptor></key>"),
            "plain");

        var check = repository.EnsureAllElementsAreProtected;

        check.Should().Throw<InvalidOperationException>().WithMessage("*unprotected key 'plain'*");
    }

    [IntegrationTest]
    public async Task GetAllElements_ReturnsElementsInTheOrderTheyWereStored()
    {
        await using var harness = await CreateHarnessAsync();
        var repository = harness.CreateKeyRepository();
        repository.StoreElement(new XElement("revocation", new XAttribute("id", "first")), "first");
        repository.StoreElement(new XElement("revocation", new XAttribute("id", "second")), "second");

        repository.GetAllElements().Select(element => element.Attribute("id")!.Value).Should().Equal("first", "second");
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresDataProtectionKeyRepositoryTests));

    private static ServiceProvider BuildNode(ControlPlaneStateHarness harness)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("Honua.Server");
        services.Configure<KeyManagementOptions>(options => options.XmlRepository = harness.CreateKeyRepository());
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildManagedNode(ControlPlaneStateHarness harness, IManagedWrappingKey wrappingKey)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("Honua.Server");
        services.Configure<KeyManagementOptions>(options => options.XmlRepository = harness.CreateKeyRepository());
        ManagedKeyRingProtection.Register(services, _ => wrappingKey);
        return services.BuildServiceProvider();
    }

    private sealed class FakeWrappingKey(byte[] key) : IManagedWrappingKey
    {
        public Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
            {
            using var aes = Aes.Create();
            aes.Key = key;
            return Task.FromResult(aes.EncryptKeyWrapPadded(plaintext));
        }

        public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
            {
            using var aes = Aes.Create();
            aes.Key = key;
            return Task.FromResult(aes.DecryptKeyWrapPadded(ciphertext));
        }
    }
}
