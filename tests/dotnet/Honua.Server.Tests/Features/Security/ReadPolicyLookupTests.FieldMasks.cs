// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Authorization;
using Honua.Infrastructure.Authentication;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Security;

public sealed partial class ReadPolicyLookupTests
{
    [Collection("Database.AdminAuthorization")]
    [Protocol(TestProtocols.Infrastructure)]
    [Operation(Operations.SecurityTesting)]
    public sealed class FieldMaskLookupPostgresTests(DatabaseFixtureAdapter fixture) : IAsyncLifetime
    {
        private string _schema = null!;

        public async Task InitializeAsync()
        {
            _schema = await fixture.CreateIsolatedSchemaAsync(nameof(FieldMaskLookupPostgresTests));
            await fixture.ExecuteAsync($"""
                CREATE TABLE IF NOT EXISTS {_schema}.rbac_field_mask_policies (
                    policy_id uuid PRIMARY KEY, role text, service text, layer text, attribute text,
                    description text, created_at timestamptz, updated_at timestamptz);
                """);
        }

        public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

        [IntegrationTest]
        [SecurityTest]
        public async Task ResolveAsync_AnonymousMultiplePublications_ReadsCurrentMasksOncePerResolution()
        {
            var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
            provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
                .Returns(async call => (DbConnection)await fixture.DataSource.OpenConnectionAsync(call.Arg<CancellationToken>()));
            var store = new PostgresFieldMaskPolicyStore(provider, _schema);
            var resource = CreateParcelsResource();
            var source = CreateMaskSource(resource, store, CreateUnmatchedPrincipal("anonymous"));

            await AssertMasksAsync([]);
            await store.CreatePolicyAsync(new() { Service = "ALPHA", Layer = "PARCELS", Role = "reader", Attribute = "phone" });
            await store.CreatePolicyAsync(new() { Service = "other", Layer = "*", Role = "*", Attribute = "wrong_service" });
            await store.CreatePolicyAsync(new() { Service = "*", Layer = "other", Role = "*", Attribute = "wrong_layer" });
            await AssertMasksAsync(["phone"]);
            await store.CreatePolicyAsync(new() { Service = "beta", Layer = "*", Role = "*", Attribute = "owner" });
            await AssertMasksAsync(["phone", "owner"]);

            async Task AssertMasksAsync(string[] expected)
            {
                provider.ClearReceivedCalls();
                (await source.ResolveAsync(resource)).Should().BeEquivalentTo(expected);
                await provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
            }
        }
    }

    [UnitTheory]
    [InlineData("anonymous", "  owner  ", new[] { "owner", "phone" })]
    [InlineData("anonymous", "  ", new[] { "phone" })]
    [InlineData("admin", "  owner  ", new[] { "owner" })]
    [InlineData("admin", "  ", new string[0])]
    public async Task ResolveAsync_NoRoles_AppliesWildcardAndRetainsNamedRoleUnionForNonAdmin(
        string caller, string wildcard, string[] expected)
    {
        var principal = caller == "admin"
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim("permission", "admin:*")], "ApiKey"))
            : CreateUnmatchedPrincipal("anonymous");
        var store = LayerMaskStore([
            Mask(wildcard),
            new() { Role = "reader", Service = "alpha", Layer = "parcels", Attribute = "phone" },
            new() { Role = "other", Service = "beta", Layer = "*", Attribute = " PHONE " },
        ]);
        var resource = CreateParcelsResource();

        var actual = await CreateMaskSource(resource, store, principal).ResolveAsync(resource);

        actual.Should().BeEquivalentTo(expected);
        await ((ILayerFieldMaskPolicyLookup)store).Received(1).GetPoliciesForLayerAsync(
            Arg.Is<IReadOnlyCollection<string>>(names => names.Count == 2 && names.Contains("alpha") && names.Contains("beta")),
            "parcels", Arg.Any<CancellationToken>());
        await store.DidNotReceiveWithAnyArgs().GetEffectivePoliciesAsync(default!, default!, default!);
        await store.DidNotReceiveWithAnyArgs().ListPoliciesAsync();
    }

    [UnitTheory]
    [InlineData("*")]
    [InlineData("reader")]
    public async Task ResolveAsync_NoRolesAndObjectIdMasked_RefusesLayer(string policyRole)
    {
        var resource = CreateParcelsResource();
        var store = LayerMaskStore([new()
        {
            Role = policyRole, Service = "*", Layer = policyRole == "*" ? "*" : "parcels", Attribute = MetadataV2ObjectIdField.ResolveName(resource)
        }]);
        var source = CreateMaskSource(resource, store, CreateUnmatchedPrincipal("anonymous"));

        await Assert.ThrowsAsync<ResourceAccessDeniedException>(() => source.ResolveAsync(resource));
    }

    [UnitTest]
    public async Task ResolveAsync_LayerLookupCancelled_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var store = LayerMaskStore([]);
        ((ILayerFieldMaskPolicyLookup)store).GetPoliciesForLayerAsync(
            Arg.Any<IReadOnlyCollection<string>>(), "parcels", cancellation.Token)
            .Returns(Task.FromException<IReadOnlyList<FieldMaskPolicy>>(new OperationCanceledException(cancellation.Token)));
        var resource = CreateParcelsResource();
        var source = CreateMaskSource(resource, store, CreateUnmatchedPrincipal("anonymous"));

        await Assert.ThrowsAsync<OperationCanceledException>(() => source.ResolveAsync(resource, cancellation.Token));
    }

    [UnitTest]
    public async Task ResolveAsync_WithRole_KeepsPerServiceEffectivePolicyLookup()
    {
        var store = LayerMaskStore([]);
        store.GetEffectivePoliciesAsync(Arg.Is<IReadOnlyList<string>>(roles => roles.Contains("reader")),
            Arg.Any<string>(), "parcels", Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<FieldMaskPolicy>>([
                new FieldMaskPolicy
                {
                    Role = "reader",
                    Service = "*",
                    Layer = "*",
                    Attribute = call.ArgAt<string>(1)
                }
            ]));
        var resource = CreateParcelsResource();
        var source = CreateMaskSource(resource, store, Principal("reader", "west"));

        (await source.ResolveAsync(resource)).Should().BeEquivalentTo("alpha", "beta");
        await ((ILayerFieldMaskPolicyLookup)store).DidNotReceiveWithAnyArgs()
            .GetPoliciesForLayerAsync(default!, default!);
    }

    private static IFieldMaskPolicyStore LayerMaskStore(IReadOnlyList<FieldMaskPolicy> policies)
    {
        var store = Substitute.For<IFieldMaskPolicyStore, ILayerFieldMaskPolicyLookup>();
        ((ILayerFieldMaskPolicyLookup)store).GetPoliciesForLayerAsync(
            Arg.Any<IReadOnlyCollection<string>>(), "parcels", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(policies));
        return store;
    }

    private static FieldMaskSource CreateMaskSource(
        MetadataV2Object resource, IFieldMaskPolicyStore store, ClaimsPrincipal principal)
        => new(new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = principal } },
            store, CreateGraph(resource, 2), Options.Create(new RbacOptions()), NullLogger<FieldMaskSource>.Instance);
}
