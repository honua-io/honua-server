// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Security;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Security;

// Each case submits a job through the job service and then runs the job it recorded against the database.
[Collection("Database")]
[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Query)]
public sealed class PublishedLayerJobInputTests(PublishedLayerScopeMatrixFixture fixture)
    : IClassFixture<PublishedLayerScopeMatrixFixture>
{
    private const string SourceProcess = "conversion.feature-project";
    private const string DatasetNumber = "0";
    private const string OwnerRole = "dataset-owner";
    private const string UnfilteredLayer = WebAppFixture.TestServiceId + "/0";
    private const string FilteredLayer = PublishedLayerScopeMatrixFixture.FilteredService + "/41";

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData(DatasetNumber, "admin")]
    [InlineData(UnfilteredLayer, "analyst")]
    public async Task SubmitJob_WholeDatasetOrUnfilteredLayer_JobReadsEveryRow(string layer, string role)
    {
        fixture.ShowLayersToBackgroundWork();

        var names = await RunAsync(await SubmitAsync(layer, role));

        names.Should().HaveCount((int)fixture.AllRows)
            .And.Contain([PublishedLayerScopeMatrixFixture.ShownRow, PublishedLayerScopeMatrixFixture.HiddenRow]);
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData("admin")]
    [InlineData("analyst")]
    public async Task SubmitJob_FilteredLayer_JobReadsOnlyTheRowsOfThatLayer(string role)
    {
        fixture.ShowLayersToBackgroundWork();

        var names = await RunAsync(await SubmitAsync(FilteredLayer, role));

        names.Should().Equal(PublishedLayerScopeMatrixFixture.ShownRow);
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task SubmitJob_UnnamedInputOfLayersWithDifferentFilters_IsRefused()
    {
        fixture.ShowLayersToBackgroundWork();

        var submit = () => SubmitAsync(DatasetNumber, "analyst");

        (await submit.Should().ThrowAsync<GeoprocessingValidationException>()).Which.Message.Should().Contain("service/layer number");
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task SubmitJob_UnnamedInputGrantedThroughOneLayer_JobReadsThatLayer()
    {
        fixture.RestrictUnfilteredLayerTo(OwnerRole);
        try
        {
            fixture.ShowLayersToBackgroundWork();

            var names = await RunAsync(await SubmitAsync(DatasetNumber, "analyst"));
            var throughTheOtherLayer = () => SubmitAsync(UnfilteredLayer, "analyst");

            names.Should().Equal(PublishedLayerScopeMatrixFixture.ShownRow);
            await throughTheOtherLayer.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        }
        finally
        {
            fixture.RestrictUnfilteredLayerTo(null);
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData(FilteredLayer)]
    [InlineData(DatasetNumber)]
    public async Task SubmitEnrichment_CallerMayReadOnlyTheFilteredLayer_JobReadsThatLayer(string source)
    {
        fixture.RestrictUnfilteredLayerTo(OwnerRole);
        try
        {
            fixture.ShowLayersToBackgroundWork();

            var job = await SubmitEnrichmentAsync(source);
            var throughTheOtherLayer = () => SubmitEnrichmentAsync(UnfilteredLayer);

            var input = job.Audit.SubmitterSecurityContext!.InputLayers.Should().ContainSingle().Which;
            input.StorageLayerId.Should().Be(0);
            fixture.App.GetCurrentV2GraphSnapshot().Index.PublicationsById[input.LayerId].LayerIndex
                .Should().Be(PublishedLayerScopeMatrixFixture.FilteredIndex);
            await throughTheOtherLayer.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        }
        finally
        {
            fixture.RestrictUnfilteredLayerTo(null);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task SubmitJob_DifferentLayersOfOneDataset_AreDifferentRequests()
    {
        fixture.ShowLayersToBackgroundWork();

        var filtered = await SubmitAsync(FilteredLayer, "admin");
        var unfiltered = await SubmitAsync(UnfilteredLayer, "admin");

        // A retry with the same idempotency key is matched by this fingerprint.
        filtered.Audit.RequestFingerprint.Should().NotBe(unfiltered.Audit.RequestFingerprint);
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task SubmitJob_LayerNamedOnceAndNumberedOnce_IsRefused()
    {
        fixture.ShowLayersToBackgroundWork();

        var submit = () => SubmitAsync(
            "admin",
            "analytics.spatial-join",
            new Dictionary<string, string> { ["layerId"] = FilteredLayer, ["joinLayerId"] = DatasetNumber });

        (await submit.Should().ThrowAsync<GeoprocessingValidationException>()).Which.Message.Should().Contain("through one layer");
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task ExecuteJob_InputLayerNoLongerPublished_ReadsNothing()
    {
        fixture.ShowLayersToBackgroundWork();
        var job = await SubmitAsync(FilteredLayer, "analyst");
        var submitter = job.Audit.SubmitterSecurityContext!;
        var withdrawn = job with
        {
            Audit = job.Audit with
            {
                SubmitterSecurityContext = submitter with
                {
                    InputLayers = [.. submitter.InputLayers!.Select(static input => input with { LayerId = "withdrawn" })],
                },
            },
        };

        var result = await ExecuteAsync(withdrawn, new List<string>());

        result.Status.Should().NotBe(ExecutionJobStatus.Succeeded);
    }

    [IntegrationTheory]
    [Endpoint("POST /mcp tools/call honua_publish_result")]
    [InlineData(UnfilteredLayer, OwnerRole)]
    [InlineData(DatasetNumber, "admin")]
    public async Task PublishResult_JobReadRowsThatNotEveryUserMayRead_IsRefused(string layer, string role)
    {
        fixture.RestrictUnfilteredLayerTo(OwnerRole);
        try
        {
            fixture.ShowLayersToBackgroundWork();
            var otherUser = () => SubmitAsync(UnfilteredLayer, "analyst");
            await otherUser.Should().ThrowAsync<GeoprocessingAuthorizationException>();
            var job = await SubmitAsync(layer, role);
            (await RunAsync(job)).Should().Contain(PublishedLayerScopeMatrixFixture.HiddenRow);

            var publish = () => EnsureAudienceNotWidenedAsync(job);

            (await publish.Should().ThrowAsync<GeoprocessingPreconditionFailedException>())
                .Which.Message.Should().Contain("not every signed-in user may read");
        }
        finally
        {
            fixture.RestrictUnfilteredLayerTo(null);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /mcp tools/call honua_publish_result")]
    public async Task PublishResult_AdministratorReadADatasetPublishedOnlyWithAFilter_IsRefused()
    {
        var previous = fixture.WithdrawUnfilteredLayer();
        try
        {
            fixture.ShowLayersToBackgroundWork();
            var job = await SubmitAsync(DatasetNumber, "admin");
            (await RunAsync(job)).Should().Contain(PublishedLayerScopeMatrixFixture.HiddenRow);

            var publish = () => EnsureAudienceNotWidenedAsync(job);

            await publish.Should().ThrowAsync<GeoprocessingPreconditionFailedException>();
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    // The job is submitted while the dataset has only the unfiltered layer, which is replaced by the filtered one afterwards.
    [IntegrationTest]
    [Endpoint("POST /mcp tools/call honua_publish_result")]
    public async Task PublishResult_LayerThatTheJobReadIsReplaced_IsRefusedAndTheJobReadsNothing()
    {
        var previous = fixture.WithdrawFilteredLayer();
        try
        {
            fixture.ShowLayersToBackgroundWork();
            var job = await SubmitAsync(DatasetNumber, "analyst");
            (await RunAsync(job)).Should().Contain(PublishedLayerScopeMatrixFixture.HiddenRow);
            fixture.App.MutateV2Graph(_ => previous);
            _ = fixture.WithdrawUnfilteredLayer();
            fixture.ShowLayersToBackgroundWork();

            var publish = () => EnsureAudienceNotWidenedAsync(job);
            var rerun = await ExecuteAsync(job, []);

            await publish.Should().ThrowAsync<GeoprocessingPreconditionFailedException>();
            rerun.Status.Should().NotBe(ExecutionJobStatus.Succeeded);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData(DatasetNumber)]
    [InlineData(FilteredLayer)]
    public async Task ResumeApprovedJob_RecordedLayerIsReplaced_IsRefused(string layer)
    {
        var previous = fixture.WithdrawUnfilteredLayer();
        try
        {
            fixture.ShowLayersToBackgroundWork();
            var proposal = ProposalFor(await SubmitAsync(layer, "analyst"), layer);
            await CreateJobService().ResumeApprovedJobAsync(proposal);
            fixture.App.MutateV2Graph(_ => previous);
            _ = fixture.WithdrawFilteredLayer();
            if (layer == FilteredLayer)
            {
                MoveUnfilteredLayerToTheNameOfTheFilteredOne();
            }

            fixture.ShowLayersToBackgroundWork();

            var resume = () => CreateJobService().ResumeApprovedJobAsync(proposal);

            (await resume.Should().ThrowAsync<GeoprocessingValidationException>())
                .Which.Message.Should().Contain("submit it again");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task ResumeApprovedJob_AnotherLayerWasPublishedSince_ReadsTheRecordedLayer()
    {
        var previous = fixture.WithdrawUnfilteredLayer();
        try
        {
            fixture.ShowLayersToBackgroundWork();
            var proposal = ProposalFor(await SubmitAsync(DatasetNumber, "analyst"), DatasetNumber);
            fixture.App.MutateV2Graph(_ => previous);
            fixture.ShowLayersToBackgroundWork();

            var names = await RunAsync(await CreateJobService().ResumeApprovedJobAsync(proposal));

            names.Should().Equal(PublishedLayerScopeMatrixFixture.ShownRow);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    private static GeoprocessExecutionPayload ProposalFor(ExecutionJobRecord submitted, string layer) => new()
    {
        Plan = PlanOf(SourceProcess, SourceInputs(layer)),
        RequestedBy = "submitter",
        SubmitterSecurityContext = submitted.Audit.SubmitterSecurityContext,
    };

    private void MoveUnfilteredLayerToTheNameOfTheFilteredOne()
        => fixture.App.MutateV2Graph(static graph =>
        {
            var named = graph.Publications.First(static layer =>
                layer.LayerIndex == PublishedLayerScopeMatrixFixture.FilteredIndex
                && layer.Metadata.Id == "pub-layer-0" + PublishedLayerScopeMatrixFixture.FilteredSuffix);
            return graph with
            {
                Publications = [.. graph.Publications.Select(layer => layer.Metadata.Id == "pub-layer-0"
                    ? layer with { ServiceId = named.ServiceId, LayerIndex = named.LayerIndex }
                    : layer)],
            };
        });

    [IntegrationTheory]
    [Endpoint("POST /mcp tools/call honua_publish_result")]
    [InlineData(FilteredLayer, "analyst")]
    [InlineData(FilteredLayer, "admin")]
    [InlineData(DatasetNumber, "analyst")]
    public async Task PublishResult_JobReadTheLayerThatEveryUserMayRead_IsAdmitted(string layer, string role)
    {
        fixture.RestrictUnfilteredLayerTo(OwnerRole);
        try
        {
            fixture.ShowLayersToBackgroundWork();
            var job = await SubmitAsync(layer, role);

            var publish = () => EnsureAudienceNotWidenedAsync(job);

            await publish.Should().NotThrowAsync();
        }
        finally
        {
            fixture.RestrictUnfilteredLayerTo(null);
        }
    }

    private async Task EnsureAudienceNotWidenedAsync(ExecutionJobRecord job)
    {
        await using var scope = fixture.App.GetService<IServiceScopeFactory>().CreateAsyncScope();
        await PublishResultMaterializer.EnsureAudienceNotWidenedAsync(
            new DefaultHttpContext { RequestServices = scope.ServiceProvider }, job, CancellationToken.None);
    }

    // Enrichment decides access from the request that is being answered.
    private async Task<ExecutionJobRecord> SubmitEnrichmentAsync(string source)
    {
        await using var scope = fixture.App.GetService<IServiceScopeFactory>().CreateAsyncScope();
        var request = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = Submitter("analyst") },
        };
        try
        {
            return await SubmitAsync(
                "analyst",
                "enrichment.enrich",
                new Dictionary<string, string> { ["layerId"] = source, ["datasetId"] = "none" });
        }
        finally
        {
            request.HttpContext = null;
        }
    }

    private static ClaimsPrincipal Submitter(string role)
        => new(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "submitter"), new Claim(ClaimTypes.NameIdentifier, "submitter"), new Claim(ClaimTypes.Role, role)],
            "Test"));

    private Task<ExecutionJobRecord> SubmitAsync(string layer, string role)
        => SubmitAsync(role, SourceProcess, SourceInputs(layer));

    private static Dictionary<string, string> SourceInputs(string layer)
        => new() { ["layerId"] = layer, ["targetSrid"] = "3857" };

    private async Task<ExecutionJobRecord> SubmitAsync(string role, string processId, Dictionary<string, string> inputs)
        => await CreateJobService().SubmitJobAsync(PlanOf(processId, inputs), null, Submitter(role));

    private static AnalysisPlan PlanOf(string processId, Dictionary<string, string> inputs) => new()
    {
        PlanId = "layer-input",
        IntentId = "layer-input",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "read",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = processId,
                Inputs = inputs,
            },
        ],
    };

    private GeoprocessingJobService CreateJobService()
    {
        var authorization = Substitute.For<IOperatorAuthorizationEvaluator>();
        authorization
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        var approval = Substitute.For<IOperatorApprovalEvaluator>();
        approval.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>()).Returns(ApprovalRequirement.NotRequired());
        var jobs = Substitute.For<IExecutionJobStore>().WithTrySet();
        jobs.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        return new GeoprocessingJobService(
            Substitute.For<IUniversalProgressStore>(),
            [],
            authorization,
            approval,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            Options(),
            jobs,
            Substitute.For<IJobQueue>(),
            layerAccessAuthorizer: fixture.App.GetService<ILayerAccessAuthorizer>(),
            serviceScopeFactory: fixture.App.GetService<IServiceScopeFactory>(),
            workerPresence: new StubJobWorkerPresence(RuntimeProfiles.Native));
    }

    private async Task<string[]> RunAsync(ExecutionJobRecord job)
    {
        var artifacts = new List<string>();
        var result = await ExecuteAsync(job, artifacts);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        var artifact = artifacts.Should().ContainSingle().Which;
        using var features = JsonDocument.Parse(Convert.FromBase64String(artifact[(artifact.IndexOf(',') + 1)..]));
        return
        [
            .. features.RootElement.GetProperty("features").EnumerateArray()
                .Select(static feature => feature.GetProperty("properties").TryGetProperty("name", out var name) ? name.GetString() ?? "" : ""),
        ];
    }

    private async Task<JobExecutionResult> ExecuteAsync(ExecutionJobRecord job, List<string> artifacts)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IDagFeatureSource>(new HonuaLayerDagSource(
                fixture.App.GetService<IStreamingFeatureStore>(), fixture.App.GetService<IMetadataV2GraphProvider>()))
            .BuildServiceProvider();
        var executor = new LayerFeatureProjectExecutor(
            services.GetRequiredService<IServiceScopeFactory>(), Options(), NullLogger<LayerFeatureProjectExecutor>.Instance);
        var context = Substitute.For<IJobExecutionContext>();
        context.When(target => target.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => artifacts.Add(call.ArgAt<string>(0)));
        using var scope = JobSecurityScope.Begin(job.Audit.SubmitterSecurityContext);
        return await executor.ExecuteAsync(job with { Status = ExecutionJobStatus.Running }, context, CancellationToken.None);
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> Options()
    {
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        return options;
    }
}
