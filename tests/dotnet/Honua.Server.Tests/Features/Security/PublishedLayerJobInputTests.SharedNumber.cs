// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing;
using Honua.Server.Tests.Features.Protocols.Cog;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Security;

// The dataset of these jobs has storage layer number 0, and so has a raster.
public sealed partial class PublishedLayerJobInputTests
{
    private const string RasterLayer = WebAppFixture.TestServiceId + "/77";
    private const string OtherLayer = WebAppFixture.TestServiceId + "/1";
    private const string NameCount = """[{"statisticType":"count","onStatisticField":"name","outStatisticFieldName":"n"}]""";

    public static TheoryData<string, string, bool> FeatureJobs
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var rasterFirst in new[] { true, false })
            {
                data.Add(SourceProcess, "layerId", rasterFirst);
                data.Add("analytics.buffer-aggregate", "layerId", rasterFirst);
                data.Add("generalization.dissolve", "layerId", rasterFirst);
                data.Add("analytics.spatial-join", "layerId", rasterFirst);
                data.Add("analytics.spatial-join", "joinLayerId", rasterFirst);
            }

            return data;
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [MemberData(nameof(FeatureJobs))]
    public async Task NamedLayer_NumberSharedWithARaster_JobReadsItsFeatures(string processId, string parameter, bool rasterFirst)
    {
        var previous = ShareNumber(rasterFirst, featureRole: null, rasterRole: OwnerRole);
        try
        {
            var job = await SubmitAsync("analyst", processId, InputsOf(processId, parameter, UnfilteredLayer));

            (await RunAsync(job)).Should().NotBeEmpty();
            var recorded = job.Audit.SubmitterSecurityContext!.InputLayers!.Single(static input => input.StorageLayerId == 0).LayerId;
            fixture.App.GetCurrentV2GraphSnapshot().Index.PublicationsById[recorded].ResourceId.Should().Be("res-layer-0");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData("carryFields", "missing", true)]
    [InlineData("carryFields", "missing", false)]
    [InlineData("outStatistics", """[{"statisticType":"count","onStatisticField":"missing","outStatisticFieldName":"n"}]""", true)]
    [InlineData("outStatistics", """[{"statisticType":"count","onStatisticField":"missing","outStatisticFieldName":"n"}]""", false)]
    public async Task SpatialJoin_FieldTheJoinedFeaturesDoNotHave_IsRefused(string parameter, string value, bool rasterFirst)
    {
        var previous = ShareNumber(rasterFirst, featureRole: null, rasterRole: null);
        try
        {
            var job = await SubmitAsync("analyst", "analytics.spatial-join", new Dictionary<string, string>
            {
                ["layerId"] = OtherLayer,
                ["joinLayerId"] = UnfilteredLayer,
                [parameter] = value,
            });

            var result = await ExecuteAsync(job, []);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("missing");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NumberedLayer_NumberSharedWithARaster_IsAnsweredForTheFeatures(bool rasterFirst)
    {
        var previous = ShareNumber(rasterFirst, featureRole: OwnerRole, rasterRole: null);
        try
        {
            var others = () => SubmitAsync(DatasetNumber, "analyst");
            var owner = await SubmitAsync(DatasetNumber, OwnerRole);

            await others.Should().ThrowAsync<GeoprocessingAuthorizationException>();
            (await RunAsync(owner)).Should().HaveCount((int)fixture.AllRows);
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData(DatasetNumber, true)]
    [InlineData(DatasetNumber, false)]
    [InlineData(RasterLayer, true)]
    [InlineData(RasterLayer, false)]
    public async Task RasterJob_NumberSharedWithFeatures_IsAnsweredForTheRaster(string input, bool rasterFirst)
    {
        var previous = ShareNumber(rasterFirst, featureRole: null, rasterRole: OwnerRole);
        try
        {
            var hidden = () => SubmitRasterJobAsync(input);
            await hidden.Should().ThrowAsync<GeoprocessingAuthorizationException>();
            fixture.App.MutateV2Graph(_ => previous);
            ShareNumber(rasterFirst, featureRole: OwnerRole, rasterRole: null);

            var readable = await SubmitRasterJobAsync(input);

            readable.Audit.SubmitterSecurityContext!.InputLayers.Should().ContainSingle().Which.LayerId.Should().Be("pub-image-test");
            string.Concat(readable.Spec.Parameters.Values).Should().Contain("test.tif");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /mcp tools/call honua_publish_result")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishResult_NumberSharedWithARaster_IsDecidedForTheFeatures(bool rasterFirst)
    {
        var previous = ShareNumber(rasterFirst, featureRole: OwnerRole, rasterRole: null);
        try
        {
            var restricted = await SubmitAsync(DatasetNumber, OwnerRole);
            var publishRestricted = () => EnsureAudienceNotWidenedAsync(restricted);
            await publishRestricted.Should().ThrowAsync<GeoprocessingPreconditionFailedException>();
            fixture.App.MutateV2Graph(_ => previous);
            ShareNumber(rasterFirst, featureRole: null, rasterRole: OwnerRole);
            var open = await SubmitAsync(DatasetNumber, OwnerRole);

            var publishOpen = () => EnsureAudienceNotWidenedAsync(open);

            await publishOpen.Should().NotThrowAsync();
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData("1", true)]
    [InlineData("101", false)]
    [InlineData("987654", false)]
    public async Task NumberBesideANamedLayer_IsAcceptedOnlyForALayerOfThatService(string joinLayer, bool isAccepted)
    {
        var previous = ShareNumber(rasterFirst: true, featureRole: null, rasterRole: null);
        try
        {
            var submit = () => SubmitAsync("analyst", "analytics.spatial-join", new Dictionary<string, string>
            {
                ["layerId"] = UnfilteredLayer,
                ["joinLayerId"] = joinLayer,
            });

            if (isAccepted)
            {
                (await RunAsync(await submit())).Should().NotBeEmpty();
            }
            else
            {
                (await submit.Should().ThrowAsync<GeoprocessingValidationException>())
                    .Which.Message.Should().Contain("does not mean one layer of the service this step names");
            }
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task ExecuteJob_LayerUnpublishedAfterSubmission_FailsAndSaysSo()
    {
        var previous = ShareNumber(rasterFirst: true, featureRole: null, rasterRole: null);
        try
        {
            var job = await SubmitAsync(UnfilteredLayer, "analyst");
            fixture.WithdrawUnfilteredLayer();
            fixture.ShowLayersToBackgroundWork();

            var result = await ExecuteAsync(job, []);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.ErrorMessage.Should().Contain("no longer published");
        }
        finally
        {
            fixture.App.MutateV2Graph(_ => previous);
        }
    }

    private static Dictionary<string, string> InputsOf(string processId, string parameter, string layer) => processId switch
    {
        SourceProcess => SourceInputs(layer),
        "analytics.buffer-aggregate" => new() { [parameter] = layer, ["distance"] = "10", ["groupByFields"] = "name" },
        "generalization.dissolve" => new() { [parameter] = layer, ["groupByFields"] = "name" },
        _ => new()
        {
            ["layerId"] = OtherLayer,
            ["joinLayerId"] = OtherLayer,
            [parameter] = layer,
            ["carryFields"] = "name",
            ["outStatistics"] = NameCount,
        },
    };

    private async Task<ExecutionJobRecord> SubmitRasterJobAsync(string layer)
    {
        await using var catalog = CatalogRasterSourceResolverTests.CatalogWithRasterOf(0, fixture.App.GetCurrentV2GraphSnapshot());
        return await CreateJobService(CatalogRasterSourceResolverTests.CreateResolver(catalog)).SubmitJobAsync(
            PlanOf("surface.hillshade", new Dictionary<string, string> { ["layerId"] = layer }), null, Submitter("analyst"));
    }

    // Publishes the raster in the service of the dataset. Returns the graph to restore.
    private MetadataV2Graph ShareNumber(bool rasterFirst, string? featureRole, string? rasterRole)
    {
        var previous = fixture.WithdrawFilteredLayer();
        fixture.App.MutateV2Graph(graph => graph with
        {
            StorageBindings = [.. graph.StorageBindings.OrderBy(binding => (binding.ResourceId == "res-image-test") == rasterFirst ? 0 : 1)],
            Resources =
            [
                .. graph.Resources.Select(resource => resource.Metadata.Id switch
                {
                    "res-layer-0" => resource with { AccessPolicy = PolicyFor(featureRole) },
                    "res-image-test" => resource with { AccessPolicy = PolicyFor(rasterRole) },
                    _ => resource,
                }),
            ],
            Publications =
            [
                .. graph.Publications.Select(static layer => layer.Metadata.Id == "pub-image-test"
                    ? layer with { ServiceId = "svc-test", LayerIndex = 77, ServiceLocalId = "77" }
                    : layer),
            ],
        });
        fixture.ShowLayersToBackgroundWork();
        return previous;
    }

    private static AccessPolicy PolicyFor(string? role)
        => role is null ? new AccessPolicy { AllowAnonymous = true } : new AccessPolicy { AllowedRoles = [role] };
}
