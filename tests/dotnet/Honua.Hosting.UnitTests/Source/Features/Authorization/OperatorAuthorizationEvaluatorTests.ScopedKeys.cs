// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Authorization;

public sealed partial class OperatorAuthorizationEvaluatorTests
{
    [UnitTheory]
    [InlineData("read:*")]
    [InlineData("read:parcels")]
    [InlineData(null)]
    public async Task Evaluate_ScopedAdminReadKey_AllowedOnlyForReadsAndCatalogDiscovery(string? readGrant)
    {
        string[] grants = readGrant is null ? ["agent", "admin:read"] : ["agent", "admin:read", readGrant];

        var allowed = await AllowedRequestsAsync(CreateScopedAdminKeyPrincipal(grants));

        allowed.Should().BeEquivalentTo(Enum.GetValues<OperatorResourceType>()
            .Select(static resourceType => (resourceType, OperatorOperation.Read))
            .Append((OperatorResourceType.Catalog, OperatorOperation.Discover)));
    }

    [UnitTheory]
    [InlineData("read:*")]
    [InlineData("read:parcels")]
    [InlineData("read:parcels/roads")]
    public async Task Evaluate_ReadGrantKey_AllowedOnlyForCatalogDiscovery(string readGrant)
    {
        var allowed = await AllowedRequestsAsync(CreateScopedKeyPrincipal("agent", readGrant));

        allowed.Should().Equal((OperatorResourceType.Catalog, OperatorOperation.Discover));
    }

    [UnitTheory]
    [InlineData("agent")]
    [InlineData("ops:read")]
    [InlineData("execute:parcels/buffer")]
    [InlineData("read:")]
    [InlineData("read:*/roads")]
    public async Task Evaluate_KeyWithoutAUsableReadGrant_IsRefusedCatalogDiscovery(string grant)
    {
        (await AllowedRequestsAsync(CreateScopedKeyPrincipal("agent", grant))).Should().BeEmpty();
    }

    [UnitTest]
    public async Task Evaluate_ReadPermissionWithoutAKeyRole_IsRefusedCatalogDiscovery()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Role, "viewer"), new Claim("permission", "read:*")],
            "TestScheme"));

        (await AllowedRequestsAsync(principal)).Should().BeEmpty();
    }

    private async Task<List<(OperatorResourceType ResourceType, OperatorOperation Operation)>> AllowedRequestsAsync(ClaimsPrincipal principal)
    {
        var allowed = new List<(OperatorResourceType, OperatorOperation)>();
        foreach (var resourceType in Enum.GetValues<OperatorResourceType>())
        {
            foreach (var operation in Enum.GetValues<OperatorOperation>())
            {
                var request = new OperatorAuthorizationRequest { ResourceType = resourceType, Operation = operation };
                if ((await _evaluator.EvaluateAsync(principal, request)).IsAllowed)
                {
                    allowed.Add((resourceType, operation));
                }
            }
        }

        return allowed;
    }

    private static ClaimsPrincipal CreateScopedKeyPrincipal(params string[] permissions)
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, LayerScopedWriteKey.ScopedKeyRole),
                new Claim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole),
                .. LayerScopedWriteKey.KeyClaims("key-scoped", "reader", permissions),
            ],
            "TestScheme"));
}
