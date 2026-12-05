// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Authentication;

// Every stored grant combination signs in with exactly one role, and the order is fixed: a layer-scoped
// write key first, then an approved-operation grant, then full administration, then narrower
// administrative grants, and otherwise an ordinary scoped key.
public sealed class ApiKeyRoleClassificationTests
{
    [UnitTheory]
    [InlineData("layer-write-key", "write:parcels/0")]
    [InlineData("layer-write-key", "write:parcels/0", "admin:read")]
    [InlineData("layer-write-key", "write:parcels/0", "ops:propose", "admin:read")]
    [InlineData("layer-write-key", "write:parcels/0", "admin:operation:dataset.stage.import")]
    [InlineData("admin", "write:parcels/0", "admin:write")]
    [InlineData("admin", "write:parcels/0", "admin:*")]
    [InlineData("approved-operation", "admin:operation:dataset.stage.import", "admin:operation:tenant:tenant-a")]
    [InlineData("approved-operation", "admin:operation:dataset.stage.import", "admin:operation:tenant:tenant-a", "admin:*")]
    [InlineData("admin")]
    [InlineData("admin", "admin")]
    [InlineData("admin", "*")]
    [InlineData("admin", "admin:*")]
    [InlineData("admin", "admin:write")]
    [InlineData("admin", "admin:manage")]
    [InlineData("admin", "agent", "admin:write")]
    [InlineData("scoped-admin-key", "admin:read")]
    [InlineData("scoped-admin-key", "admin:users")]
    [InlineData("scoped-admin-key", "ops:propose", "admin:read")]
    [InlineData("scoped-api-key", "ops:read")]
    [InlineData("scoped-api-key", "ops:propose")]
    [InlineData("scoped-api-key", "agent")]
    [InlineData("scoped-api-key", "read:parcels/0")]
    public async Task StoredGrants_SignInWithTheirOneRole(string expectedRole, params string[] grants)
    {
        var store = new InMemoryAdminApiKeyStore();
        var key = await store.CreateAsync("classified", grants, expiresAt: null, createdBy: "test", CancellationToken.None);
        var dependencies = new ApiKeyAuthenticationDependencies(
            Options.Create(new ApiKeyAuthenticationOptions { EnvironmentName = "Test" }),
            adminApiKeyStore: store);

        var validation = await ApiKeyAuthenticationHandler.ValidateApiKeyAsync(
            new ApiKeyPresentation(key.Key, "ApiKey", null), dependencies, NullLogger.Instance, CancellationToken.None);

        validation.Success.Should().NotBeNull();
        validation.Success!.Principal!.FindAll(ClaimTypes.Role).Select(claim => claim.Value)
            .Should().Equal([expectedRole]);
        ApiKeyRole.For(key.Record.Permissions).Should().Be(expectedRole);
    }
}
