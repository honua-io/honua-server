// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.PackageReview.Abstractions;
using Honua.Core.Features.PackageReview.Domain;
using Honua.Core.Features.PackageReview.Services;
using Honua.Server.Features.WorkflowPackages;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.PackageReview;

[Protocol(TestProtocols.Admin)]
public sealed class PackageReviewEstimateAndAuthoringNodeTests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WhenAdapterComputesExpensiveEstimate_EmitsCostWarning()
    {
        var adapter = Substitute.For<IPackageFamilyReviewAdapter>();
        adapter.PackageFamily.Returns(PackageReviewFamilies.AnalysisPlan);
        adapter.ReviewAsync(Arg.Any<PackageReviewRequest>(), Arg.Any<PackageReviewContext>(), Arg.Any<CancellationToken>())
            .Returns(new PackageFamilyReviewResult
            {
                Estimate = new PackageEstimate { DurationSeconds = 45, CostWeight = 2, Confidence = "medium" }
            });
        var service = new PackageReviewService([adapter], TimeProvider.System);
        using var payload = JsonDocument.Parse("{}");

        var response = await service.ReviewAsync(new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackagePayload = payload.RootElement.Clone(),
            Estimate = null
        });

        response.Findings.Should().ContainSingle(f => f.Code == "expensive_preview_estimate");
        response.Status.Should().Be(PackageReviewStatus.Warning);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WhenAdapterComputesLowCostEstimate_DoesNotEmitCostWarning()
    {
        var adapter = Substitute.For<IPackageFamilyReviewAdapter>();
        adapter.PackageFamily.Returns(PackageReviewFamilies.AnalysisPlan);
        adapter.ReviewAsync(Arg.Any<PackageReviewRequest>(), Arg.Any<PackageReviewContext>(), Arg.Any<CancellationToken>())
            .Returns(new PackageFamilyReviewResult
            {
                Estimate = new PackageEstimate { DurationSeconds = 5, CostWeight = 1, Confidence = "medium" }
            });
        var service = new PackageReviewService([adapter], TimeProvider.System);
        using var payload = JsonDocument.Parse("{}");

        var response = await service.ReviewAsync(new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackagePayload = payload.RootElement.Clone(),
            Estimate = null
        });

        response.Findings.Should().NotContain(f => f.Code == "expensive_preview_estimate");
        response.Status.Should().Be(PackageReviewStatus.Ready);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task AuthoringWorkflowNodeProvider_ListsAllNodesAsNotExecutable()
    {
        var provider = new AuthoringWorkflowNodeProvider();

        var nodes = await provider.ListNodesAsync();

        nodes.Should().NotBeEmpty();
        nodes.Should().OnlyContain(node => !node.CapabilityFlags.Executable);
    }
}
