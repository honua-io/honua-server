// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Admin.Exports;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed partial class PublicExportPromotionTests
{
    private const int PolicyReadsBeforeCopy = 2;

    [UnitTest]
    public async Task PromoteAsync_WhenLatePolicyReadFailsForAnAlreadyPublicExport_KeepsItPublicAndRequestsASweep()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { RlsSource = new PolicyOutageAfterReads(PolicyReadsBeforeCopy) });
        harness.PublicStorage.Objects["data/publications/parcels/v0/collection.json"] = [1];
        await harness.StateStore.SavePromotedAsync(
            RoadsRecord() with { PublicationId = "parcels", Version = "v0" }, CancellationToken.None);

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.Promoted);
        harness.PublicStorage.Objects.Keys.Should().Contain("data/publications/parcels/v0/collection.json")
            .And.Contain("data/publications/parcels/v1/collection.json");
        harness.StateStore.Promoted["parcels"].Version.Should().Be("v1");
        harness.StateStore.Revocations.Should().BeEmpty();
        harness.PromoterLogs.Diagnostics.Should().Contain("parcels").And.Contain(PolicyOutageAfterReads.Message);
        harness.Revocation.TryTakeSweepRequest().Should().BeTrue();
    }

    [UnitTest]
    public async Task PromoteAsync_WhenLatePolicyReadFailsForAFirstPromotion_WithdrawsTheCopyAndRecordsWhy()
    {
        var harness = PromotionHarness.Create(new PromotionScenario { RlsSource = new PolicyOutageAfterReads(PolicyReadsBeforeCopy) });

        var result = await harness.Promoter.PromoteAsync(harness.Input, CancellationToken.None);

        result.Status.Should().Be(PublicExportDeliveryStatus.StaysSignedIn);
        result.Reason.Should().Be(PublicExportEligibility.ReasonPolicyEvaluationFailed);
        harness.StateStore.Promoted.Should().BeEmpty();
        harness.PublicStorage.Objects.Keys.Should()
            .NotContain(key => key.StartsWith("data/publications/parcels/", StringComparison.Ordinal));
        harness.StateStore.Revocations.Values.Should().ContainSingle()
            .Which.Reason.Should().Be(PublicExportRevocationService.ReasonPolicyUnverified);
        harness.PromoterLogs.Diagnostics.Should().Contain("layer pub-parcels").And.Contain(PolicyOutageAfterReads.Message);
    }

    private sealed class PolicyOutageAfterReads(int successfulReads) : IRowLevelSecurityFilterSource
    {
        public const string Message = "policy database unreachable";

        private int _reads;

        public Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => ++_reads > successfulReads
                ? throw new InvalidOperationException(Message)
                : Task.FromResult<SqlFragment?>(null);
    }
}
