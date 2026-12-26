// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.PackageReview.Domain;
using Honua.Geoprocessing;
using Honua.PackageReview;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.PackageReview;

[Protocol(TestProtocols.Admin)]
public sealed class AnalysisPlanPackageReviewAdapterTests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WhenValidatePlanThrowsValidationException_ReturnsInvalidPayloadFinding()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Throws(new GeoprocessingValidationException("Plan step dependency graph contains a cycle."));
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);

        var result = await adapter.ReviewAsync(CreateRequest(), CreateContext(), CancellationToken.None);

        result.PreviewPlan.Should().BeNull();
        result.Findings.Should().ContainSingle(f =>
            f.Code == "invalid_analysis_plan_payload" &&
            f.Evidence.Any(e => e.Actual != null && e.Actual.Contains("contains a cycle", StringComparison.Ordinal)));
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WhenDryRunPlanThrowsValidationException_ReturnsInvalidPayloadFindingWithoutPreview()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new PlanValidationResult { IsExecutable = true });
        jobService.DryRunPlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Throws(new GeoprocessingValidationException("Plan failed catalog validation: UNKNOWN_PROCESS."));
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);

        var result = await adapter.ReviewAsync(CreateRequest(includePreview: true), CreateContext(), CancellationToken.None);

        result.PreviewPlan.Should().BeNull();
        result.Estimate.Should().BeNull();
        result.Findings.Should().ContainSingle(f =>
            f.Code == "invalid_analysis_plan_payload" &&
            f.Evidence.Any(e => e.Actual != null && e.Actual.Contains("UNKNOWN_PROCESS", StringComparison.Ordinal)));
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WithRoleContext_PreservesRoleClaimsForApprovalEvaluation()
    {
        ClaimsPrincipal? capturedPrincipal = null;
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Do<ClaimsPrincipal>(p => capturedPrincipal = p))
            .Returns(new PlanValidationResult { IsExecutable = true });
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);
        var context = new PackageReviewContext
        {
            ActorId = "admin",
            SubjectId = "subject-admin",
            TenantId = "tenant-a",
            Scopes = ["packages.review"],
            Roles = ["admin"]
        };

        await adapter.ReviewAsync(CreateRequest(), context, CancellationToken.None);

        capturedPrincipal.Should().NotBeNull();
        capturedPrincipal!.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be("subject-admin");
        capturedPrincipal.Claims.Should().Contain(c => c.Type == ClaimTypes.Role && c.Value == "admin");
        capturedPrincipal.Claims.Should().Contain(c => c.Type == "roles" && c.Value == "admin");
        capturedPrincipal.Claims.Should().Contain(c => c.Type == "tenant_id" && c.Value == "tenant-a");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_TypedRasterSources_PreserveCanonicalPlanBindings()
    {
        AnalysisPlan? capturedPlan = null;
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ValidatePlan(Arg.Do<AnalysisPlan>(plan => capturedPlan = plan), Arg.Any<ClaimsPrincipal>())
            .Returns(new PlanValidationResult { IsExecutable = false });
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);
        var descriptor = new ObjectStoreCogRasterSourceDescriptor
        {
            Version = "object-v1",
            Provider = CloudStorageProvider.AwsS3,
            StoreReference = "imagery-prod",
            ObjectKey = "tenant/source.tif",
            Content = new RasterContentIdentity
            {
                SizeBytes = 4096,
                MediaType = "image/tiff",
                ETag = "etag-1",
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = "tenant-a",
                AuthorizationSnapshotReference = "auth-snapshot-1",
            },
        };
        var descriptorJson = RasterSourceJson.Serialize(descriptor);
        using var document = JsonDocument.Parse(
            $$"""
            {
              "planId": "plan-raster",
              "intentId": "intent-raster",
              "steps": [
                {
                  "stepId": "step-raster",
                  "kind": "Geoprocess",
                  "processId": "raster.reproject",
                  "rasterSources": { "source": {{descriptorJson}} }
                }
              ]
            }
            """);
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackagePayload = document.RootElement.Clone(),
        };

        await adapter.ReviewAsync(request, CreateContext(), CancellationToken.None);

        capturedPlan.Should().NotBeNull();
        var source = capturedPlan!.Steps.Single().RasterSources.Single();
        source.Key.Should().Be("source");
        source.Value.Should().BeEquivalentTo(descriptor);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WithUndefinedNumericArtifactKind_ReturnsInvalidPayloadFinding()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);
        using var document = JsonDocument.Parse(
            """
            {
              "planId": "plan-1",
              "intentId": "intent-1",
              "steps": [{ "stepId": "step-1", "kind": "Geoprocess", "processId": "geometry.buffer" }],
              "outputs": [ "999" ]
            }
            """);
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackagePayload = document.RootElement.Clone(),
        };

        var result = await adapter.ReviewAsync(request, CreateContext(), CancellationToken.None);

        result.Findings.Should().ContainSingle(f => f.Code == "invalid_analysis_plan_payload");
        jobService.DidNotReceive().ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>());
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WithUndefinedNumericStepKind_ReturnsInvalidPayloadFinding()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);
        using var document = JsonDocument.Parse(
            """
            {
              "planId": "plan-1",
              "intentId": "intent-1",
              "steps": [{ "stepId": "step-1", "kind": "999", "processId": "geometry.buffer" }],
              "outputs": [ "FeatureLayer" ]
            }
            """);
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackagePayload = document.RootElement.Clone(),
        };

        var result = await adapter.ReviewAsync(request, CreateContext(), CancellationToken.None);

        result.Findings.Should().ContainSingle(f => f.Code == "invalid_analysis_plan_payload");
        jobService.DidNotReceive().ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>());
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_WithMalformedPayloadJsonType_DoesNotLeakJsonExceptionDetails()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);
        using var document = JsonDocument.Parse("""{ "steps": "not-an-array" }""");
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackagePayload = document.RootElement.Clone(),
        };

        var result = await adapter.ReviewAsync(request, CreateContext(), CancellationToken.None);

        result.Findings.Should().ContainSingle(f => f.Code == "invalid_analysis_plan_payload");
        var actual = result.Findings[0].Evidence.Single().Actual;
        actual.Should().Be("Analysis plan payload JSON is malformed or has an unexpected shape.");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_RasterSourceWithoutSourceType_ReturnsInvalidPayloadFinding()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);
        using var document = JsonDocument.Parse(
            """
            {
              "planId": "plan-raster-missing-type",
              "intentId": "intent-raster",
              "steps": [
                {
                  "stepId": "step-1",
                  "kind": "Geoprocess",
                  "processId": "raster.slope",
                  "rasterSources": {
                    "dem": {
                      "version": "object-v1",
                      "objectKey": "tenant/source.tif"
                    }
                  }
                }
              ],
              "outputs": [ "RasterLayer" ]
            }
            """);
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackagePayload = document.RootElement.Clone(),
        };

        var result = await adapter.ReviewAsync(request, CreateContext(), CancellationToken.None);

        result.Findings.Should().ContainSingle(f => f.Code == "invalid_analysis_plan_payload");
        jobService.DidNotReceive().ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>());
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_DryRunWithoutDurationEstimate_OmitsDurationAndReportsLowConfidence()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new PlanValidationResult { IsExecutable = true });
        jobService.DryRunPlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new DryRunResult { DurationEstimateAvailable = false, EstimatedDurationSeconds = 0 });
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);

        var result = await adapter.ReviewAsync(CreateRequest(includePreview: true), CreateContext(), CancellationToken.None);

        result.Estimate.Should().NotBeNull();
        result.Estimate!.DurationSeconds.Should().BeNull();
        result.Estimate.Confidence.Should().Be("low");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ReviewAsync_DryRunWithPositiveDurationEstimate_ReportsDurationAndMediumConfidence()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new PlanValidationResult { IsExecutable = true });
        jobService.DryRunPlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new DryRunResult { DurationEstimateAvailable = true, EstimatedDurationSeconds = 12 });
        var adapter = new AnalysisPlanPackageReviewAdapter(jobService);

        var result = await adapter.ReviewAsync(CreateRequest(includePreview: true), CreateContext(), CancellationToken.None);

        result.Estimate.Should().NotBeNull();
        result.Estimate!.DurationSeconds.Should().Be(12);
        result.Estimate.Confidence.Should().Be("medium");
    }

    private static PackageReviewRequest CreateRequest(bool includePreview = false)
    {
        using var document = JsonDocument.Parse(
            """
            {
              "planId": "plan-1",
              "intentId": "intent-1",
              "steps": [
                {
                  "stepId": "step-1",
                  "kind": "Geoprocess",
                  "processId": "geometry.buffer"
                }
              ],
              "outputs": [ "FeatureLayer" ]
            }
            """);

        return new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            IncludePreviewPlan = includePreview,
            PackagePayload = document.RootElement.Clone()
        };
    }

    private static PackageReviewContext CreateContext()
        => new()
        {
            ActorId = "tester",
            Scopes = ["packages.review"]
        };
}
