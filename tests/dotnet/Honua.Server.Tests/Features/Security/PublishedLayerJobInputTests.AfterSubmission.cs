// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Security;

// What still holds for the recorded layer when the job is approved or its result is published later.
public sealed partial class PublishedLayerJobInputTests
{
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

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task ResumeApprovedJob_SubmitterIsAnAdministratorByNow_ReadsTheRecordedLayer()
    {
        var submitted = await SubmitAsync(FilteredLayer, "analyst");
        var proposal = ProposalFor(submitted, DatasetNumber);
        var submitter = proposal.SubmitterSecurityContext!;
        var promoted = proposal with { SubmitterSecurityContext = submitter with { Claims = [.. submitter.Claims, .. Submitter("admin").Claims.Where(static claim => claim.Type == ClaimTypes.Role).Select(static claim => new JobSecurityClaim(claim.Type, claim.Value))] } };

        var names = await RunAsync(await CreateJobService().ResumeApprovedJobAsync(promoted));

        names.Should().Equal(PublishedLayerScopeMatrixFixture.ShownRow);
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
}
