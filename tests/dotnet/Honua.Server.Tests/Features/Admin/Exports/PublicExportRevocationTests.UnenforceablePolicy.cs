// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed partial class PublicExportRevocationTests
{
    private const string FilterOnMissingFieldValue = "missing = 1";
    private const string FilterOnMissingFieldPresence = "missing IS NULL";
    private const string UnparseableFilter = "((";

    [UnitTheory]
    [InlineData(FilterOnMissingFieldValue)]
    [InlineData(FilterOnMissingFieldPresence)]
    [InlineData(UnparseableFilter)]
    public async Task SweepEligibility_WhenRowPolicyCannotBeEnforced_RevokesExport(string policyFilter)
    {
        var policies = new InMemoryRlsPolicyStore();
        await policies.CreatePolicyAsync(ParcelsRowPolicy(policyFilter));
        using var setup = CreatePolicyFailureSetup(StoredPolicies(policies, new InMemoryFieldMaskPolicyStore()));

        var sweep = await setup.Service.SweepEligibilityAsync(CancellationToken.None);

        AssertOnlyParcelsRevokedAsUnenforceable(setup, sweep);
    }

    [UnitTest]
    public async Task SweepEligibility_WhenFieldPolicyMasksTheObjectId_RevokesExport()
    {
        var masks = new InMemoryFieldMaskPolicyStore();
        await masks.CreatePolicyAsync(new FieldMaskPolicy { Role = "*", Service = "*", Layer = "parcels", Attribute = "objectid" });
        using var setup = CreatePolicyFailureSetup(StoredPolicies(new InMemoryRlsPolicyStore(), masks));

        var sweep = await setup.Service.SweepEligibilityAsync(CancellationToken.None);

        AssertOnlyParcelsRevokedAsUnenforceable(setup, sweep);
    }

    [UnitTest]
    public async Task SweepEligibility_WhenStoredPoliciesCannotBeRead_KeepsExport()
    {
        var unreadable = Substitute.For<IRlsPolicyStore>();
        unreadable.GetEffectivePoliciesAsync(
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<RlsPolicy>>(new TimeoutException("policy table unreachable")));
        using var setup = CreatePolicyFailureSetup(StoredPolicies(unreadable, new InMemoryFieldMaskPolicyStore()));

        var sweep = await setup.Service.SweepEligibilityAsync(CancellationToken.None);

        sweep.UnverifiedExportCount.Should().Be(2);
        setup.StateStore.Promoted.Keys.Should().BeEquivalentTo(["parcels", "roads"]);
        setup.StateStore.Revocations.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(FilterOnMissingFieldValue, typeof(ArgumentException))]
    [InlineData(UnparseableFilter, typeof(ArgumentException))]
    [InlineData(FilterOnMissingFieldPresence, typeof(InvalidOperationException))]
    public async Task ResolveRowFilter_WhenPolicyCannotBeEnforced_ThrowsTheFamilyRequestHandlersMap(
        string policyFilter, Type expectedFamily)
    {
        var policies = new InMemoryRlsPolicyStore();
        await policies.CreatePolicyAsync(ParcelsRowPolicy(policyFilter));
        var source = new RowLevelSecurityFilterSource(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) } },
            policies,
            OpenGraphProvider(),
            CreateFilterService(),
            Options.Create(new RbacOptions()),
            NullLogger<RowLevelSecurityFilterSource>.Instance);
        var parcels = OpenGraph().Graph.Resources.Single(resource => resource.Metadata.Id == "res-parcels");

        var failure = await Record.ExceptionAsync(() => source.ResolveAsync(parcels));

        failure.Should().BeAssignableTo(expectedFamily);
    }

    [UnitTest]
    public async Task EvaluateSnapshot_WhenOneLayerIsUnverifiedAndTheNextIsRestricted_IsIneligible()
    {
        var eligibility = CreatePolicyEligibility(new ToggleableThrowingRlsSource(_ => true));
        var open = OpenGraph().Graph;
        var unverified = open.Publications.Single(layer => layer.Metadata.Id == "pub-parcels");
        var restricted = unverified with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-parcels-restricted", Name = "parcels-restricted" },
            LayerIndex = 2,
            PermanentFilter = new MetadataV2PermanentFilter { Expression = "status = 'public'" }
        };
        var snapshot = new MetadataV2GraphSnapshot(
            open with { Publications = [unverified, restricted] }, "etag-two-layers", DateTimeOffset.UtcNow);

        var result = await eligibility.EvaluateSnapshotAsync(
            snapshot, new PublicExportLayerTarget("svc-parcels", "res-parcels", LayerId: null), CancellationToken.None);

        result.Status.Should().Be(PublicExportEligibilityStatus.Ineligible);
        result.Reason.Should().Be(PublicExportEligibility.ReasonRowFilter);
    }

    private static void AssertOnlyParcelsRevokedAsUnenforceable(
        PolicyFailureSetup setup, PublicExportEligibilitySweepResult sweep)
    {
        sweep.UnverifiedExportCount.Should().Be(0);
        setup.StateStore.Promoted.Keys.Should().Equal("roads");
        setup.PublicStorage.Objects.Keys.Should().NotContain("data/publications/parcels/v1/collection.json");
        setup.StateStore.Revocations.Values.Should().ContainSingle(revocation =>
            revocation.PublicationId == "parcels" && revocation.State == PublicExportRevocationState.Completed);
        setup.ServiceLogs.Diagnostics.Should().Contain(PublicExportEligibility.ReasonPolicyUnenforceable);
    }

    private static RlsPolicy ParcelsRowPolicy(string policyFilter)
        => new()
        {
            Role = "*",
            Service = "*",
            Layer = "parcels",
            Attribute = "county",
            ClaimType = "county",
            FilterExpression = policyFilter
        };

    private static PolicyFailureOptions StoredPolicies(IRlsPolicyStore rowPolicies, InMemoryFieldMaskPolicyStore fieldMasks)
        => new()
        {
            RoadsAllowAnonymous = true,
            ConfigurePolicies = services => services
                .AddLogging()
                .AddSingleton(rowPolicies)
                .AddSingleton<IFieldMaskPolicyStore>(fieldMasks)
                .AddSingleton<IMetadataV2GraphProvider>(OpenGraphProvider())
                .AddSingleton<IFilterExpressionService>(CreateFilterService())
        };

    private static MetadataV2GraphSnapshot OpenGraph()
        => BuildPolicyGraph(new PolicyGraphAccess { ParcelsAllowAnonymous = true, RoadsAllowAnonymous = true });

    private static DynamicGraphProvider OpenGraphProvider() => new(OpenGraph);

    private static FilterExpressionService CreateFilterService()
        => new(new FilterExpressionTranslator(new PostgresSqlFilterTranslator(useJsonAttributes: true)));
}
