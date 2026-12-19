// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using Honua.Ai.AnalysisContent;
using Honua.Core.Features.AnalysisContent.Abstractions;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.AnalysisContent;

[Protocol(TestProtocols.Admin)]
public sealed class AnalysisContentOmittedCollectionsTests
{
    private const string PackageRequestJson = """
        {
          "kind": "analysisPackage",
          "name": "pkg-omitted",
          "analysisPackage": {
            "plan": {
              "planId": "plan-1",
              "intentId": "intent-1",
              "steps": [
                {
                  "stepId": "step-1",
                  "kind": "Geoprocess",
                  "processId": "buffer"
                }
              ]
            }
          }
        }
        """;

    private const string SavedQueryRequestJson = """
        {
          "kind": "savedQuery",
          "name": "sq-omitted",
          "savedQuery": {
            "layerId": 10
          }
        }
        """;

    private const string ExplicitNullPackageRequestJson = """
        {
          "kind": "analysisPackage",
          "name": "pkg-null",
          "analysisPackage": {
            "parameters": null,
            "metadata": null,
            "plan": {
              "planId": "plan-1",
              "intentId": "intent-1",
              "steps": [
                {
                  "stepId": "step-1",
                  "kind": "Geoprocess",
                  "processId": "buffer",
                  "inputs": null,
                  "dependsOn": null
                }
              ]
            }
          }
        }
        """;

    private const string ExplicitNullSavedQueryRequestJson = """
        {
          "kind": "savedQuery",
          "name": "sq-null",
          "savedQuery": {
            "layerId": 10,
            "outFields": null
          }
        }
        """;

    [UnitTheory]
    [InlineData(PackageRequestJson)]
    [InlineData(ExplicitNullPackageRequestJson)]
    [Operation(Operations.Create)]
    public async Task SubmitAnalysisPackageAsync_OmittedOrNullCollections_Succeeds(string json)
    {
        var request = JsonSerializer.Deserialize(
            json,
            AnalysisContentApiJsonContext.Default.CreateAnalysisContentItemRequest)!;
        var package = request.AnalysisPackage!;
        var store = CreateStoreWithPackage(package);
        var gp = Substitute.For<IGeoprocessingJobService>();
        gp.SubmitJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobRecord
            {
                OperationId = "job-1",
                Status = ExecutionJobStatus.Queued,
                Spec = new ExecutionJobSpec
                {
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "default",
                    WorkloadName = "buffer"
                },
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        var sut = CreateService(store, gp, Substitute.For<IFeatureReader>());

        var result = await sut.SubmitAnalysisPackageAsync(
            "item-1", 1, new RunAnalysisContentVersionCommand(null, null), Principal(), CancellationToken.None);

        Assert.Equal("job-1", result.Job.OperationId);
        Assert.NotNull(package.Parameters);
        Assert.NotNull(package.Metadata);
        Assert.NotNull(Assert.Single(package.Plan.Steps).Inputs);
    }

    [UnitTheory]
    [InlineData(PackageRequestJson)]
    [InlineData(ExplicitNullPackageRequestJson)]
    [Operation(Operations.Query)]
    public async Task EstimateVersionAsync_OmittedOrNullStepInputs_Succeeds(string json)
    {
        var request = JsonSerializer.Deserialize(
            json,
            AnalysisContentApiJsonContext.Default.CreateAnalysisContentItemRequest)!;
        var store = CreateStoreWithPackage(request.AnalysisPackage!);
        var sut = CreateService(store, Substitute.For<IGeoprocessingJobService>(), Substitute.For<IFeatureReader>());

        var result = await sut.EstimateVersionAsync(
            new AnalysisContentVersionAccess("item-1", 1, Principal()),
            CancellationToken.None);

        Assert.NotNull(result.Estimate);
    }

    [UnitTheory]
    [InlineData(SavedQueryRequestJson)]
    [InlineData(ExplicitNullSavedQueryRequestJson)]
    [Operation(Operations.Query)]
    public async Task PreviewSavedQueryAsync_OmittedOrNullOutFields_Succeeds(string json)
    {
        var request = JsonSerializer.Deserialize(
            json,
            AnalysisContentApiJsonContext.Default.CreateAnalysisContentItemRequest)!;
        var store = Substitute.For<IAnalysisContentStore>();
        store.GetVersionAsync("item-1", 1, Arg.Any<CancellationToken>())
            .Returns(BuildVersion(AnalysisContentKind.SavedQuery, request.SavedQuery, null));
        var processor = Substitute.For<IQueryProcessor>();
        processor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(QueryValidationResult.Success());
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(10, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty));
        var sut = CreateServiceWithProcessor(store, processor, reader);

        var result = await sut.PreviewSavedQueryAsync(
            new AnalysisContentVersionAccess("item-1", 1, Principal()),
            10,
            CancellationToken.None);

        Assert.NotNull(request.SavedQuery!.OutFields);
        Assert.Empty(result.Features);
    }

    private static IAnalysisContentStore CreateStoreWithPackage(AnalysisPackageContent package)
    {
        var store = Substitute.For<IAnalysisContentStore>();
        store.GetVersionAsync("item-1", 1, Arg.Any<CancellationToken>())
            .Returns(BuildVersion(AnalysisContentKind.AnalysisPackage, null, package));
        return store;
    }

    private static AnalysisContentVersion BuildVersion(
        AnalysisContentKind kind,
        SavedQueryContent? savedQuery,
        AnalysisPackageContent? package)
        => new()
        {
            ItemId = "item-1",
            Kind = kind,
            Version = 1,
            VersionId = "item-1:v1",
            ContentHash = "hash-1",
            SavedQuery = savedQuery,
            AnalysisPackage = package,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = "tester"
        };

    private static AnalysisContentService CreateService(
        IAnalysisContentStore store,
        IGeoprocessingJobService gp,
        IFeatureReader reader)
        => BuildService(new ServiceDependencies
        {
            Store = store,
            Processor = Substitute.For<IQueryProcessor>(),
            Reader = reader,
            Geoprocessing = gp
        });

    private static AnalysisContentService CreateServiceWithProcessor(
        IAnalysisContentStore store,
        IQueryProcessor processor,
        IFeatureReader reader)
        => BuildService(new ServiceDependencies
        {
            Store = store,
            Processor = processor,
            Reader = reader,
            Geoprocessing = Substitute.For<IGeoprocessingJobService>()
        });

    private static AnalysisContentService BuildService(ServiceDependencies dependencies)
    {
        var auth = Substitute.For<ILayerAccessAuthorizer>();
        auth.AuthorizeLayerAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<int>(), Arg.Any<AuthorizationOperation>(), Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        return new AnalysisContentService(
            dependencies.Store,
            CreateGraphProvider(),
            dependencies.Processor,
            new StorageLayerFeatureReaders(dependencies.Reader),
            dependencies.Geoprocessing,
            Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            auth);
    }

    private sealed record ServiceDependencies
    {
        public required IAnalysisContentStore Store { get; init; }
        public required IQueryProcessor Processor { get; init; }
        public required IFeatureReader Reader { get; init; }
        public required IGeoprocessingJobService Geoprocessing { get; init; }
    }

    private static IMetadataV2GraphProvider CreateGraphProvider()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res.10", Name = "layer10" },
            Type = MetadataV2ObjectType.Table
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "storage.10", Name = "layer10" },
            ResourceId = "res.10",
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.layer10",
            StorageLayerId = 10
        };
        var graph = new MetadataV2Graph
        {
            Environment = "dev",
            Revision = 1,
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [resource],
            StorageBindings = [binding]
        };
        var provider = Substitute.For<IMetadataV2GraphProvider>();
        provider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow));
        return provider;
    }

    private static ClaimsPrincipal Principal()
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "tester")], "test"));
}
