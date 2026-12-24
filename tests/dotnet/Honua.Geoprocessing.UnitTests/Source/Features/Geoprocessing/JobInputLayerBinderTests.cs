// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.EnrichmentCatalog.Abstractions;
using Honua.Core.Features.EnrichmentCatalog.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed class JobInputLayerBinderTests
{
    private const int DatasetNumber = 5;
    private static readonly BuiltInProcessCatalog Catalog = new();
    private static readonly ClaimsPrincipal Submitter = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "analyst")], "Test"));

    [UnitTest]
    public async Task ResolveGrantedLayers_EnrichmentDatasetOfDifferentLayers_IsReadThroughThePrimaryLayer()
    {
        await using var services = Serve("colour = 'red'", "colour = 'blue'", primary: ["blue"]);

        var layers = await GrantAsync(services, EnrichmentPlan(null), []);

        layers.Should().Equal(new JobInputLayer(DatasetNumber, "blue"));
    }

    [UnitTest]
    public async Task ResolveGrantedLayers_EnrichmentDatasetWithoutOnePrimaryLayer_IsRefused()
    {
        await using var services = Serve("colour = 'red'", "colour = 'blue'", primary: ["red", "blue"]);

        var grant = () => GrantAsync(services, EnrichmentPlan(null), []);

        (await grant.Should().ThrowAsync<GeoprocessingValidationException>()).Which.Message.Should().Contain("enrichment dataset");
    }

    [UnitTest]
    public async Task ResolveGrantedLayers_NamedInputIsAlsoTheEnrichmentDatasetOfDifferentLayers_IsRefused()
    {
        await using var services = Serve("colour = 'red'", "colour = 'blue'", primary: ["red"]);

        var grant = () => GrantAsync(services, EnrichmentPlan(null), [new(DatasetNumber, "red")]);

        await grant.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    public async Task ResolveGrantedLayers_NamedInputIsAlsoTheEnrichmentDatasetOfAlikeLayers_IsReadThroughTheNamedLayer()
    {
        await using var services = Serve("colour = 'red'", "colour = 'red'", primary: ["red"]);
        JobInputLayer[] named = [new(DatasetNumber, "red")];

        (await GrantAsync(services, EnrichmentPlan(null), named)).Should().Equal(named);
    }

    [UnitTest]
    public async Task ResolveNames_DatasetOfDifferentLayersNamedOnceAndNumberedOnce_IsRefused()
    {
        await using var services = Serve("colour = 'red'", "colour = 'blue'", primary: ["red"]);

        var resolve = () => JoinNamedWithNumberedAsync(services);

        await resolve.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    public async Task ResolveNames_DatasetOfAlikeLayersNamedOnceAndNumberedOnce_IsReadThroughTheNamedLayer()
    {
        await using var services = Serve("colour = 'red'", "colour = 'red'", primary: ["red"]);

        (await JoinNamedWithNumberedAsync(services)).NamedLayers.Should().Equal(new JobInputLayer(DatasetNumber, "red"));
    }

    [UnitTest]
    public async Task ResolveNames_LayersOfTwoDatasetsWithOneNumber_IsRefusedAsDifferentDatasets()
    {
        await using var services = Serve(PublishTwoDatasets(MetadataV2ObjectType.FeatureDataset));

        var named = () => ResolveAsync(services, "analytics.spatial-join", ("layerId", "red-service/0"), ("joinLayerId", "blue-service/0"));
        var numbered = () => ResolveAsync(services, "analytics.spatial-join", ("layerId", "blue-service/0"), ("joinLayerId", "5"));

        (await named.Should().ThrowAsync<GeoprocessingValidationException>()).Which.Message.Should().Contain("different datasets");
        await numbered.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    public async Task ResolveNames_NumberOfALayerWithoutStorage_IsRefused()
    {
        var graph = PublishTwice("colour = 'red'", "colour = 'blue'", primary: []);
        await using var services = Serve(graph with
        {
            Resources = [Dataset() with { StorageBindingIds = [], PrimaryStorageBindingId = null }],
            StorageBindings = [],
            Publications = [.. graph.Publications.Select(static layer => layer with { StorageBindingId = null, LayerIndex = DatasetNumber })],
        });

        var resolve = () => ResolveAsync(services, "analytics.spatial-join", ("layerId", $"red-service/{DatasetNumber}"), ("joinLayerId", $"{DatasetNumber}"));

        await resolve.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    public async Task ResolveGrantedLayers_NamedInputSharesTheNumberOfAnotherEnrichmentDataset_IsRefused()
    {
        await using var services = Serve(PublishTwoDatasets(MetadataV2ObjectType.FeatureDataset));

        var grant = () => GrantAsync(services, EnrichmentPlan(null), [new(DatasetNumber, "blue")]);

        (await grant.Should().ThrowAsync<GeoprocessingValidationException>()).Which.Message.Should().Contain("different datasets");
    }

    [UnitTest]
    public async Task ResolveNames_RasterInputWithTheNumberOfFeatures_IsKeptApartFromLayersOfFeatures()
    {
        await using var services = Serve(PublishTwoDatasets(MetadataV2ObjectType.RasterDataset));

        var raster = await ResolveAsync(services, "surface.hillshade", ("layerId", "blue-service/0"));
        var features = await ResolveAsync(services, "generalization.dissolve", ("layerId", "red-service/0"));
        var rasterReadAsFeatures = () => ResolveAsync(services, "generalization.dissolve", ("layerId", "blue-service/0"));

        raster.NamedLayers.Should().BeEmpty();
        raster.NamedRasters.Should().Equal(new JobInputLayer(DatasetNumber, "blue"));
        features.NamedLayers.Should().Equal(new JobInputLayer(DatasetNumber, "red"));
        features.NamedRasters.Should().BeEmpty();
        await rasterReadAsFeatures.Should().ThrowAsync<Exception>();
    }

    [UnitTest]
    public async Task EnsureLayerReadAccess_SourceLayerOfADatasetWithoutOnePrimaryLayer_IsLeftToTheBinder()
    {
        await using var services = Serve("colour = 'red'", "colour = 'blue'", primary: ["red", "blue"]);
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { RequestServices = services, User = Submitter } };
        var guard = new GeoprocessingLayerAccessGuard(accessor, null, NullLogger<GeoprocessingJobService>.Instance);

        var bound = await guard.EnsureLayerReadAccessAsync(EnrichmentPlan("5"), Submitter, CancellationToken.None);

        bound.Steps[0].Inputs[EnrichmentJobExecutor.AuthorizedSourceLayerInput].Should().Be("5");
    }

    private static Task<JobInputPlan> ResolveAsync(ServiceProvider services, string processId, params (string Name, string Value)[] inputs)
        => Binder(services).ResolveNamesAsync(
            PlanOf(processId, inputs.ToDictionary(static input => input.Name, static input => input.Value)), new(Catalog, Submitter), CancellationToken.None);

    private static Task<JobInputPlan> JoinNamedWithNumberedAsync(ServiceProvider services)
    {
        var plan = PlanOf("analytics.spatial-join", new Dictionary<string, string> { ["layerId"] = "red-service/0", ["joinLayerId"] = "5" });
        return Binder(services).ResolveNamesAsync(plan, new(Catalog, Submitter), CancellationToken.None);
    }

    private static Task<IReadOnlyList<JobInputLayer>> GrantAsync(ServiceProvider services, AnalysisPlan plan, JobInputLayer[] named)
        => Binder(services).ResolveGrantedLayersAsync(
            new JobInputPlan(plan, named), new(Catalog, Submitter, new JobSecurityContext("analyst", null, [])), CancellationToken.None);

    private static JobInputLayerBinder Binder(ServiceProvider services)
        => new(NullLayerAccessAuthorizer.Instance, new HttpContextAccessor(), services.GetRequiredService<IServiceScopeFactory>());

    private static AnalysisPlan EnrichmentPlan(string? sourceLayer)
    {
        var inputs = new Dictionary<string, string>
        {
            ["datasetId"] = "boundaries",
            [EnrichmentJobExecutor.AuthorizedDatasetLayerInput] = "5",
        };
        if (sourceLayer is not null)
        {
            inputs["layerId"] = sourceLayer;
        }

        return PlanOf(EnrichmentJobExecutor.HandledProcessId, inputs);
    }

    private static AnalysisPlan PlanOf(string processId, Dictionary<string, string> inputs) => new()
    {
        PlanId = "plan",
        IntentId = "intent",
        Steps = [new AnalysisPlanStep { StepId = "step", Kind = AnalysisPlanStepKind.Geoprocess, ProcessId = processId, Inputs = inputs }],
    };

    private static ServiceProvider Serve(string redFilter, string blueFilter, string[] primary)
        => Serve(PublishTwice(redFilter, blueFilter, primary));

    private static ServiceProvider Serve(MetadataV2Graph graph)
    {
        var metadata = Substitute.For<IMetadataV2GraphProvider>();
        metadata.GetCurrentAsync(Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(new MetadataV2GraphSnapshot(graph, "test", DateTimeOffset.UnixEpoch));
        var datasets = Substitute.For<IEnrichmentDatasetResolver>();
        datasets.ResolveAsync("boundaries", Arg.Any<CancellationToken>()).Returns(new EnrichmentDatasetDefinition(
            "boundaries", "Boundaries", "boundary", DatasetNumber, "intersects", DistanceMeters: null, Attributes: ["name"],
            Attribution: null, MinimumEdition: HonuaEdition.Pro, Source: "config"));
        return new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(metadata)
            .AddSingleton(datasets)
            .BuildServiceProvider();
    }

    private static MetadataV2Graph PublishTwice(string redFilter, string blueFilter, string[] primary)
    {
        return new MetadataV2Graph
        {
            Services = [Service("red"), Service("blue")],
            Resources = [Dataset()],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "storage" },
                    ResourceId = "dataset",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    StorageLayerId = DatasetNumber,
                    Locator = "public.parcels",
                },
            ],
            Publications =
            [
                Layer("red", redFilter) with { IsPrimary = primary.Contains("red") },
                Layer("blue", blueFilter) with { IsPrimary = primary.Contains("blue") },
            ],
        };
    }

    // The blue layer belongs to a dataset of its own, which has the same storage layer number.
    private static MetadataV2Graph PublishTwoDatasets(MetadataV2ObjectType blueType)
    {
        var graph = PublishTwice("colour = 'red'", "colour = 'blue'", primary: []);
        return graph with
        {
            Resources =
            [
                .. graph.Resources,
                Dataset() with
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "blue-dataset", Name = "blue-dataset" },
                    Type = blueType,
                    StorageBindingIds = ["blue-storage"],
                    PrimaryStorageBindingId = "blue-storage",
                },
            ],
            StorageBindings =
            [
                .. graph.StorageBindings,
                graph.StorageBindings[0] with { Metadata = new MetadataV2ObjectMetadata { Id = "blue-storage" }, ResourceId = "blue-dataset" },
            ],
            Publications =
            [
                .. graph.Publications.Select(layer => layer.Metadata.Id == "blue"
                    ? layer with { ResourceId = "blue-dataset", StorageBindingId = "blue-storage" }
                    : layer),
            ],
        };
    }

    private static MetadataV2Object Dataset() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "dataset", Name = "parcels" },
        Type = MetadataV2ObjectType.FeatureDataset,
        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        StorageBindingIds = ["storage"],
        PrimaryStorageBindingId = "storage",
    };

    private static MetadataV2Service Service(string name) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"{name}-service", Name = $"{name}-service" },
        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
    };

    private static MetadataV2Layer Layer(string name, string filter) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = name, Name = name },
        ResourceId = "dataset",
        ServiceId = $"{name}-service",
        StorageBindingId = "storage",
        LayerIndex = 0,
        PublicationType = MetadataV2LayerType.OgcCollection,
        PermanentFilter = new MetadataV2PermanentFilter { Expression = filter },
    };
}
