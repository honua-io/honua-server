// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Security;

public sealed partial class ReadPolicyLookupTests
{
    [UnitTest]
    public async Task ResolveAsync_ValidatedSnapshot_ReusesScopesButReadsCurrentPoliciesAndPrincipal()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource", Name = "parcels" }
        };
        var graph = CreateGraph(resource, 1);
        var authorized = await graph.GetCurrentAsync();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, "reader"), new Claim("region", "west")], "Test"))
        };
        var accessor = new HttpContextAccessor { HttpContext = context };
        ValidatedMetadataSnapshot.Remember(context, resource, authorized);
        graph.Snapshot = new MetadataV2GraphSnapshot(authorized.Graph with
        {
            Services = [new() { Metadata = new() { Id = "alpha", Name = "beta" } }]
        }, "changed", DateTimeOffset.UtcNow);
        var rows = new InMemoryRlsPolicyStore();
        var fields = new InMemoryFieldMaskPolicyStore();
        await AddPoliciesAsync("alpha", "*", "initial");
        await AddPoliciesAsync("beta", "*", "next_graph");
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Normalize(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.ArgAt<FilterExpression>(0));
        filters.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => FilterTranslationResult.Success(call.ArgAt<FilterExpression>(0), new SqlFragment("TRUE", [])));
        var options = Options.Create(new RbacOptions());
        var rls = new RowLevelSecurityFilterSource(accessor, rows, graph, filters, options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, fields, graph, options, NullLogger<FieldMaskSource>.Instance);

        await AssertFieldsAsync(["initial"]);
        graph.Calls.Should().Be(1, "both sources reuse the authorized resource snapshot");
        await AddPoliciesAsync("alpha", "*", "new_policy");
        await AssertFieldsAsync(["initial", "new_policy"]);
        await AddPoliciesAsync("alpha", "other", "other_principal");
        // Named-role policy now exists for "other": unmatched non-admin callers fail closed even with role='*' present.
        (await masks.ResolveAsync(resource)).Should().BeEquivalentTo("initial", "new_policy", "other_principal");
        (await rls.ResolveAsync(resource))!.Sql.Should().Be("FALSE");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "other"), new Claim("region", "east")], "Test"));
        await AssertFieldsAsync(["initial", "new_policy", "other_principal"]);
        // Anonymous callers without a matching named role also fail closed when named-role policies exist.
        context.User = new ClaimsPrincipal(new ClaimsIdentity());
        (await masks.ResolveAsync(resource)).Should().BeEquivalentTo("initial", "new_policy", "other_principal");
        (await rls.ResolveAsync(resource))!.Sql.Should().Be("FALSE");
        graph.Calls.Should().Be(1);

        // Equal IDs are insufficient: a different canonical object must resolve
        // current metadata, as must the next request and background use.
        ValidatedMetadataSnapshot.Find(context, resource with { }).Should().BeNull();
        ValidatedMetadataSnapshot.Find(null, resource).Should().BeNull();
        (await masks.ResolveAsync(resource with { })).Should().Equal("next_graph");
        (await rls.ResolveExpressionsAsync(resource with { })).Should().ContainSingle();
        graph.Calls.Should().Be(3);
        accessor.HttpContext = new DefaultHttpContext();
        await AssertFieldsAsync(["next_graph"]);
        graph.Calls.Should().Be(5);
        ValidatedMetadataSnapshot.Remember(context, resource with { }, graph.Snapshot!);
        ValidatedMetadataSnapshot.Find(context, resource).Should().BeNull();

        async Task AssertFieldsAsync(string[] expected)
        {
            (await masks.ResolveAsync(resource)).Should().BeEquivalentTo(expected);
            (await rls.ResolveExpressionsAsync(resource))
                .Select(expression => ((PropertyReference)((BinaryExpression)expression).Left).PropertyName)
                .Should().BeEquivalentTo(expected);
        }

        async Task AddPoliciesAsync(string service, string role, string attribute)
        {
            await rows.CreatePolicyAsync(new RlsPolicy
            {
                Service = service,
                Role = role,
                Layer = "parcels",
                Attribute = attribute,
                ClaimType = "region"
            });
            await fields.CreatePolicyAsync(new FieldMaskPolicy
            {
                Service = service,
                Role = role,
                Layer = "parcels",
                Attribute = attribute
            });
        }
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task ResolveAsync_PublicationScopes_PreservesPoliciesWithoutRedundantLookups(int serviceCount)
    {
        var rlsStore = new InMemoryRlsPolicyStore();
        var maskStore = new InMemoryFieldMaskPolicyStore();
        foreach (var service in new[] { "*", "ALPHA", "beta", "other" })
        {
            await AddPoliciesAsync(service, "reader", "parcels", service == "*" ? "global" : service.ToLowerInvariant());
        }

        await AddPoliciesAsync("*", "*", "*", "all_callers");
        await AddPoliciesAsync("*", "different-role", "parcels", "wrong_role");
        await AddPoliciesAsync("*", "reader", "different-layer", "wrong_layer");

        var rlsCalls = new List<string>();
        var maskCalls = new List<string>();
        var recordingRls = Substitute.For<IRlsPolicyStore>();
        recordingRls.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                rlsCalls.Add(call.ArgAt<string>(1));
                return rlsStore.GetEffectivePoliciesAsync(call.ArgAt<IReadOnlyList<string>>(0), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<CancellationToken>(3));
            });
        var recordingMasks = Substitute.For<IFieldMaskPolicyStore>();
        recordingMasks.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                maskCalls.Add(call.ArgAt<string>(1));
                return maskStore.GetEffectivePoliciesAsync(call.ArgAt<IReadOnlyList<string>>(0), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<CancellationToken>(3));
            });

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource", Name = "parcels" }
        };
        var graph = CreateGraph(resource, serviceCount);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "reader"), new Claim("region", "west")], "Test"));
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = principal } };
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Normalize(Arg.Any<FilterExpression>(), resource).Returns(call => call.ArgAt<FilterExpression>(0));
        filters.Translate(Arg.Any<FilterExpression>(), resource)
            .Returns(call => FilterTranslationResult.Success(call.ArgAt<FilterExpression>(0), new SqlFragment("TRUE", [])));
        var options = Options.Create(new RbacOptions());
        var rls = new RowLevelSecurityFilterSource(accessor, recordingRls, graph, filters, options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, recordingMasks, graph, options, NullLogger<FieldMaskSource>.Instance);

        if (serviceCount < 0)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => rls.ResolveExpressionsAsync(resource));
            await Assert.ThrowsAsync<InvalidOperationException>(() => masks.ResolveAsync(resource));
            return;
        }

        var expressions = await rls.ResolveExpressionsAsync(resource);
        var maskedFields = await masks.ResolveAsync(resource);

        var expectedFields = new List<string> { "global", "all_callers" };
        if (serviceCount >= 1)
        {
            expectedFields.Add("alpha");
        }
        if (serviceCount >= 2)
        {
            expectedFields.Add("beta");
        }

        expressions.Select(expression => ((PropertyReference)((BinaryExpression)expression).Left).PropertyName)
            .Should().BeEquivalentTo(expectedFields, "wildcard policies remain present exactly once across all publications");
        maskedFields.Should().BeEquivalentTo(expectedFields);
        var expectedServices = serviceCount <= 0 ? new[] { "*" } : new[] { "alpha", "beta" }.Take(serviceCount).ToArray();
        rlsCalls.Should().BeEquivalentTo(expectedServices);
        maskCalls.Should().BeEquivalentTo(expectedServices);

        // A new policy must apply on the next resolution even on these same scoped sources.
        await AddPoliciesAsync("*", "reader", "parcels", "new_restriction");
        (await rls.ResolveExpressionsAsync(resource)).Should().HaveCount(expectedFields.Count + 1);
        (await masks.ResolveAsync(resource)).Should().Contain("new_restriction");

        async Task AddPoliciesAsync(string service, string role, string layer, string attribute)
        {
            await rlsStore.CreatePolicyAsync(new RlsPolicy
            {
                Service = service,
                Role = role,
                Layer = layer,
                Attribute = attribute,
                ClaimType = "region"
            });
            await maskStore.CreatePolicyAsync(new FieldMaskPolicy
            {
                Service = service,
                Role = role,
                Layer = layer,
                Attribute = attribute
            });
        }
    }

    [UnitTest]
    public async Task ResolveAsync_PolicyStoreCancellation_PropagatesToBothSources()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var token = cancellation.Token;
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource", Name = "parcels" }
        };
        var graph = CreateGraph(resource, 1);
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var rlsStore = Substitute.For<IRlsPolicyStore>();
        rlsStore.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), "parcels", token)
            .Returns(Task.FromCanceled<IReadOnlyList<RlsPolicy>>(token));
        var maskStore = Substitute.For<IFieldMaskPolicyStore>();
        maskStore.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), "parcels", token)
            .Returns(Task.FromCanceled<IReadOnlyList<FieldMaskPolicy>>(token));
        var options = Options.Create(new RbacOptions());
        var rls = new RowLevelSecurityFilterSource(accessor, rlsStore, graph, Substitute.For<IFilterExpressionService>(), options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, maskStore, graph, options, NullLogger<FieldMaskSource>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rls.ResolveAsync(resource, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => masks.ResolveAsync(resource, token));
    }

    [UnitTheory]
    [InlineData("anonymous")]
    [InlineData("scoped-api-key")]
    [InlineData("layer-write-key")]
    [InlineData("unmapped-role")]
    public async Task ResolveAsync_LayerHasPoliciesAndCallerMatchesNone_FailsClosed(string callerKind)
    {
        var resource = CreateParcelsResource();
        var graph = CreateGraph(resource, 1);
        var rlsStore = new InMemoryRlsPolicyStore();
        var maskStore = new InMemoryFieldMaskPolicyStore();
        await SeedFieldCrewPoliciesAsync(rlsStore, maskStore);
        await maskStore.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "contractor",
            Service = "*",
            Layer = "parcels",
            Attribute = "phone"
        });

        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = CreateUnmatchedPrincipal(callerKind) } };
        var options = Options.Create(new RbacOptions());
        var rls = new RowLevelSecurityFilterSource(accessor, rlsStore, graph, Substitute.For<IFilterExpressionService>(), options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, maskStore, graph, options, NullLogger<FieldMaskSource>.Instance);

        var rowFilter = await rls.ResolveAsync(resource);
        var maskedFields = await masks.ResolveAsync(resource);

        rowFilter.Should().NotBeNull("an unmatched non-admin caller must fail closed when the layer has RLS policies");
        rowFilter!.Sql.Should().Be("FALSE");
        maskedFields.Should().BeEquivalentTo("owner_ssn", "phone");
    }

    [UnitTest]
    public async Task ResolveAsync_FullAdminUnmatchedAndPolicyFreeLayer_PreservesUnfilteredAccess()
    {
        var resource = CreateParcelsResource();
        var graph = CreateGraph(resource, 1);
        var rlsStore = new InMemoryRlsPolicyStore();
        var maskStore = new InMemoryFieldMaskPolicyStore();
        var options = Options.Create(new RbacOptions());
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = CreateUnmatchedPrincipal("scoped-api-key") } };
        var rls = new RowLevelSecurityFilterSource(accessor, rlsStore, graph, Substitute.For<IFilterExpressionService>(), options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, maskStore, graph, options, NullLogger<FieldMaskSource>.Instance);

        // No policies on the layer -> remains unfiltered even for scoped keys.
        (await rls.ResolveAsync(resource)).Should().BeNull();
        (await masks.ResolveAsync(resource)).Should().BeEmpty();

        // Add field-crew policies -> full admin remains exempt when no policy matches admin.
        await SeedFieldCrewPoliciesAsync(rlsStore, maskStore);

        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "Test"))
        };
        (await rls.ResolveAsync(resource)).Should().BeNull();
        (await masks.ResolveAsync(resource)).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("anonymous")]
    [InlineData("scoped-api-key")]
    [InlineData("unmapped-role")]
    public async Task ResolveAsync_WildcardRoleAndNamedRolePolicies_DoesNotDisableFailClosedForUnmatchedCaller(string callerKind)
    {
        var resource = CreateParcelsResource();
        var graph = CreateGraph(resource, 1);
        var rlsStore = new InMemoryRlsPolicyStore();
        var maskStore = new InMemoryFieldMaskPolicyStore();
        await SeedFieldCrewPoliciesAsync(rlsStore, maskStore);
        await rlsStore.CreatePolicyAsync(new RlsPolicy
        {
            Role = "*",
            Service = "alpha",
            Layer = "parcels",
            Attribute = "tenant_id",
            ClaimType = "tenant_id"
        });
        await maskStore.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = "alpha",
            Layer = "parcels",
            Attribute = "internal_notes"
        });

        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = CreateUnmatchedPrincipal(callerKind) } };
        var options = Options.Create(new RbacOptions());
        var rls = new RowLevelSecurityFilterSource(accessor, rlsStore, graph, Substitute.For<IFilterExpressionService>(), options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, maskStore, graph, options, NullLogger<FieldMaskSource>.Instance);

        (await rls.ResolveAsync(resource))!.Sql.Should().Be("FALSE");
        (await masks.ResolveAsync(resource)).Should().BeEquivalentTo("internal_notes", "owner_ssn");
    }

    [UnitTest]
    public async Task ResolveAsync_PrincipalLessBackgroundRead_FailsClosedWhenLayerHasPoliciesAndAllowsPolicyFreeLayer()
    {
        var resource = CreateParcelsResource();
        var graph = CreateGraph(resource, 1);
        var rlsStore = new InMemoryRlsPolicyStore();
        var maskStore = new InMemoryFieldMaskPolicyStore();
        var accessor = new HttpContextAccessor { HttpContext = null };
        var options = Options.Create(new RbacOptions());
        var rls = new RowLevelSecurityFilterSource(accessor, rlsStore, graph, Substitute.For<IFilterExpressionService>(), options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, maskStore, graph, options, NullLogger<FieldMaskSource>.Instance);

        (await rls.ResolveAsync(resource)).Should().BeNull();
        (await masks.ResolveAsync(resource)).Should().BeEmpty();

        await SeedFieldCrewPoliciesAsync(rlsStore, maskStore);

        (await rls.ResolveAsync(resource))!.Sql.Should().Be("FALSE");
        (await masks.ResolveAsync(resource)).Should().BeEquivalentTo("owner_ssn");
    }

    [UnitTest]
    public async Task ResolveAsync_UnrestrictedReadRoleAndGlobalNamedRolePolicy_PreserveNonAdminAccessWithoutAdmin()
    {
        var resource = CreateParcelsResource();
        var graph = CreateGraph(resource, 1);
        var rlsStore = new InMemoryRlsPolicyStore();
        var maskStore = new InMemoryFieldMaskPolicyStore();
        // Global (service='*', layer='*') policy for contractor must not deny unrelated non-admin roles.
        await SeedGlobalContractorPoliciesAsync(rlsStore, maskStore);

        var options = Options.Create(new RbacOptions { UnrestrictedReadRoles = ["auditor"] });
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = CreateUnmatchedPrincipal("unmapped-role") } };
        var rls = new RowLevelSecurityFilterSource(accessor, rlsStore, graph, Substitute.For<IFilterExpressionService>(), options, NullLogger<RowLevelSecurityFilterSource>.Instance);
        var masks = new FieldMaskSource(accessor, maskStore, graph, options, NullLogger<FieldMaskSource>.Instance);

        (await rls.ResolveAsync(resource)).Should().BeNull();
        (await masks.ResolveAsync(resource)).Should().BeEmpty();

        // Layer-specific policy for field-crew denies unmatched analyst, but grants configured UnrestrictedReadRoles ("auditor") access.
        await SeedFieldCrewPoliciesAsync(rlsStore, maskStore);
        (await rls.ResolveAsync(resource))!.Sql.Should().Be("FALSE");
        (await masks.ResolveAsync(resource)).Should().BeEquivalentTo("owner_ssn");

        accessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "auditor")], "Test"))
        };
        (await rls.ResolveAsync(resource)).Should().BeNull();
        (await masks.ResolveAsync(resource)).Should().BeEmpty();
    }

    private static async Task SeedGlobalContractorPoliciesAsync(
        InMemoryRlsPolicyStore rlsStore,
        InMemoryFieldMaskPolicyStore maskStore)
    {
        await rlsStore.CreatePolicyAsync(new RlsPolicy
        {
            Role = "contractor",
            Service = "*",
            Layer = "*",
            Attribute = "region",
            ClaimType = "region"
        });
        await maskStore.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "contractor",
            Service = "*",
            Layer = "*",
            Attribute = "contractor_only_mask"
        });
    }

    private static MetadataV2Object CreateParcelsResource()
        => new() { Metadata = new MetadataV2ObjectMetadata { Id = "resource", Name = "parcels" } };

    private static async Task SeedFieldCrewPoliciesAsync(
        InMemoryRlsPolicyStore rlsStore,
        InMemoryFieldMaskPolicyStore maskStore)
    {
        await rlsStore.CreatePolicyAsync(new RlsPolicy
        {
            Role = "field-crew",
            Service = "alpha",
            Layer = "parcels",
            Attribute = "region",
            ClaimType = "region"
        });
        await maskStore.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "field-crew",
            Service = "alpha",
            Layer = "parcels",
            Attribute = "owner_ssn"
        });
    }

    private static ClaimsPrincipal CreateUnmatchedPrincipal(string callerKind)
        => callerKind switch
        {
            "anonymous" => new ClaimsPrincipal(new ClaimsIdentity()),
            "scoped-api-key" => new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole), new Claim("permission", "read:alpha/parcels")], "ApiKey")),
            "layer-write-key" => new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, LayerScopedWriteKey.Role), new Claim("auth_type", LayerScopedWriteKey.AuthType), new Claim("permission", "write:alpha/parcels")], "ApiKey")),
            _ => new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "analyst")], "Test")),
        };

    private static StubGraphProvider CreateGraph(MetadataV2Object resource, int serviceCount)
    {
        if (serviceCount < 0)
        {
            return new StubGraphProvider(null);
        }

        var services = new[] { "alpha", "beta" }.Take(serviceCount)
            .Select(name => new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = name, Name = name } })
            .ToArray();
        var publications = services.SelectMany(service => new[] { "first", "duplicate" }.Select(suffix => new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = service.Metadata.Id + suffix },
            ResourceId = resource.Metadata.Id,
            ServiceId = service.Metadata.Id
        })).ToArray();
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Resources = [resource],
            Services = services,
            Publications = publications
        }, "test", DateTimeOffset.UtcNow);
        return new StubGraphProvider(snapshot);
    }

    private sealed class StubGraphProvider(MetadataV2GraphSnapshot? snapshot) : IMetadataV2GraphProvider
    {
        public MetadataV2GraphSnapshot? Snapshot { get; set; } = snapshot;
        public int Calls { get; private set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Snapshot is null
                ? ValueTask.FromException<MetadataV2GraphSnapshot>(new InvalidOperationException("Graph unavailable"))
                : ValueTask.FromResult(Snapshot);
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);
    }

    [UnitTest]
    [SecurityTest]
    public async Task ResolveAsync_ScopedAttributes_PreservesScopedFallbackGlobalExclusionAndAdminDecisions()
    {
        var resource = CreateParcelsResource();
        var objectId = MetadataV2ObjectIdField.ResolveName(resource);
        var (store, accessor, masks) = CreateScopedMaskHarness(resource, serviceCount: 2, role: "reader");
        var lookup = (IScopedFieldMaskAttributeLookup)store;
        IReadOnlyList<ScopedFieldMaskMatch> attributes =
        [
            new(" Phone ") { MatchesRole = true, MatchesNamedRole = true, IsScopedLayerPolicy = true },
            new("other_scoped") { IsScopedLayerPolicy = true },
            new("global_only") { IsScopedLayerPolicy = false }
        ];
        lookup.GetScopedAttributesAsync(Arg.Is<FieldMaskScope>(scope => scope.Layer == "parcels"
                && scope.Services.Count == 2 && scope.Services.Contains("alpha") && scope.Services.Contains("beta")),
                Arg.Any<CancellationToken>())
            .Returns(_ => attributes);
        (await masks.ResolveAsync(resource)).Should().Equal("Phone");

        attributes = [new("\u2003") { MatchesRole = true, IsScopedLayerPolicy = true }, new(" Phone ") { IsScopedLayerPolicy = true }, new("global_only")];
        (await masks.ResolveAsync(resource)).Should().Equal("Phone");
        attributes = [new(objectId) { IsScopedLayerPolicy = true }];
        await Assert.ThrowsAsync<ResourceAccessDeniedException>(() => masks.ResolveAsync(resource));

        accessor.HttpContext!.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "Test"));
        (await masks.ResolveAsync(resource)).Should().BeEmpty();
        attributes = [new(objectId) { MatchesRole = true, MatchesNamedRole = true, IsScopedLayerPolicy = true }];
        await Assert.ThrowsAsync<ResourceAccessDeniedException>(() => masks.ResolveAsync(resource));
        await store.DidNotReceiveWithAnyArgs().GetEffectivePoliciesAsync(default!, default!, default!, default);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ResolveAsync_ScopedAttributeCaseCollision_RetainsOrderedPolicySpelling(int expectedLayerReads)
    {
        var matched = expectedLayerReads == 0;
        var resource = CreateParcelsResource();
        var (store, _, masks) = CreateScopedMaskHarness(resource, serviceCount: 1, role: "reader");
        var lookup = (IScopedFieldMaskAttributeLookup)store;
        var layerLookup = (ILayerFieldMaskPolicyLookup)store;
        IReadOnlyList<ScopedFieldMaskMatch> attributes =
        [
            new("phone") { MatchesRole = matched, MatchesNamedRole = matched, IsScopedLayerPolicy = true },
            new(" Phone ") { MatchesRole = matched, MatchesNamedRole = matched, IsScopedLayerPolicy = true }
        ];
        lookup.GetScopedAttributesAsync(Arg.Is<FieldMaskScope>(scope => scope.Layer == "parcels"), Arg.Any<CancellationToken>())
            .Returns(attributes);
        IReadOnlyList<FieldMaskPolicy> ordered =
        [
            new() { Role = "reader", Service = "alpha", Layer = "parcels", Attribute = " Phone " },
            new() { Role = "reader", Service = "alpha", Layer = "parcels", Attribute = "phone" }
        ];
        store.GetEffectivePoliciesAsync(Arg.Any<IReadOnlyList<string>>(), "alpha", "parcels", Arg.Any<CancellationToken>())
            .Returns(matched ? ordered : []);
        layerLookup.GetPoliciesForLayerAsync(Arg.Any<IReadOnlyCollection<string>>(), "parcels", Arg.Any<CancellationToken>())
            .Returns(ordered);

        (await masks.ResolveAsync(resource)).Should().Equal("Phone");
        await layerLookup.Received(expectedLayerReads).GetPoliciesForLayerAsync(Arg.Any<IReadOnlyCollection<string>>(),
            "parcels", Arg.Any<CancellationToken>());
    }

    private static (IFieldMaskPolicyStore Store, HttpContextAccessor Accessor, FieldMaskSource Masks) CreateScopedMaskHarness(
        MetadataV2Object resource,
        int serviceCount,
        string role)
    {
        var store = Substitute.For<IFieldMaskPolicyStore, IScopedFieldMaskAttributeLookup, ILayerFieldMaskPolicyLookup>();
        ((IScopedFieldMaskAttributeLookup)store).CanReadScopedAttributes.Returns(true);
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "Test"))
            }
        };
        var masks = new FieldMaskSource(accessor, store, CreateGraph(resource, serviceCount), Options.Create(new RbacOptions()),
            NullLogger<FieldMaskSource>.Instance);
        return (store, accessor, masks);
    }
}
