// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.EnrichmentCatalog.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class EnrichmentJobExecutorTests
{
    [UnitTheory]
    [InlineData("outputFields", "popluation", "Unknown field 'popluation' in 'outputFields'.")]
    [InlineData("outputFields", "salary", "Unknown field 'salary' in 'outputFields'.")]
    [InlineData("aggregates", "popluation:sum", "Unknown field 'popluation' in 'aggregates'.")]
    [InlineData("aggregates", "salary:sum", "Unknown field 'salary' in 'aggregates'.")]
    public async Task Enrich_UnknownOrHiddenField_RefusesWithIdenticalMessageBeforeReadingLayers(
        string parameterName,
        string parameterValue,
        string expectedFragment)
    {
        using var services = ServicesWithDatasetSchema(
            new MetadataV2Field { Name = "name" },
            new MetadataV2Field { Name = "pop" },
            new MetadataV2Field { Name = "salary", Hidden = true });

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "intersects"),
            (parameterName, parameterValue));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain(expectedFragment);
        _lastRetryable.Should().BeFalse();

        var source = (FakeLayeredDagFeatureSource)services
            .GetServices<IDagFeatureSource>()
            .Single(candidate => candidate.SourceId == HonuaLayerSourceId);
        source.RequestedLayerIds.Should().BeEmpty("invalid fields must be rejected before reading any layer");
    }

    [UnitTest]
    public async Task Enrich_VisibleSchemaFieldsAndObjectId_Succeeds()
    {
        using var services = ServicesWithDatasetSchema(
            new MetadataV2Field { Name = "name" },
            new MetadataV2Field { Name = "pop" },
            new MetadataV2Field { Name = "salary", Hidden = true });

        var (status, _) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "intersects"),
            ("outputFields", "objectid,name"),
            ("aggregates", "pop:sum"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [UnitTheory]
    [InlineData("outputFields", "{0}")]
    [InlineData("aggregates", "{0}:sum")]
    [InlineData("aggregates", "{0}:count")]
    public async Task Enrich_FieldMaskedForSubmitter_IsRefusedLikeAnUnknownField(string parameterName, string valueFormat)
    {
        using var services = ServicesWithDatasetSchema(
            ["salary"],
            new MetadataV2Field { Name = "name" },
            new MetadataV2Field { Name = "salary" });

        var masked = await RefusalForAsync("salary");
        var unknown = await RefusalForAsync("popluation");

        masked.Should().Contain($"Unknown field 'salary' in '{parameterName}'.");
        masked!.Replace("salary", "popluation", StringComparison.Ordinal).Should().Be(unknown);

        async Task<string?> RefusalForAsync(string field)
        {
            var (status, error) = await RunExpectingFailureAsync(
                services,
                ("datasetId", DatasetId),
                ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
                (parameterName, string.Format(CultureInfo.InvariantCulture, valueFormat, field)));
            status.Should().Be(ExecutionJobStatus.Failed);
            _lastRetryable.Should().BeFalse();
            return error;
        }
    }

    [UnitTest]
    public async Task Enrich_CountWithoutField_CountsMatches()
    {
        using var services = ServicesWithDatasetSchema(new MetadataV2Field { Name = "name" });

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("aggregates", "count"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!)
            .Select(static feature => Convert.ToInt64(
                feature.Attributes.GetOptionalValue(StatisticsSupport.OutputName(StatisticsSupport.StatKind.Count, string.Empty)),
                CultureInfo.InvariantCulture))
            .Should().BeEquivalentTo([2L, 1L]);
    }

    [UnitTest]
    public async Task Enrich_RegisteredDefaultMaskedForSubmitter_IsLeftOutOfTheResult()
    {
        using var services = ServicesWithDatasetSchema(
            ["name"],
            new MetadataV2Field { Name = "name" },
            new MetadataV2Field { Name = "pop" });

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().NotBeEmpty()
            .And.OnlyContain(feature => !feature.Attributes.GetNames().Contains("name"));
    }

    private static ServiceProvider ServicesWithDatasetSchema(params MetadataV2Field[] schemaFields)
        => ServicesWithDatasetSchema([], schemaFields);

    private static ServiceProvider ServicesWithDatasetSchema(string[] maskedFields, params MetadataV2Field[] schemaFields)
    {
        var baseServices = DefaultServices(dataset: Dataset());
        var services = new ServiceCollection();
        services.AddSingleton(baseServices.GetRequiredService<IEnrichmentDatasetResolver>());
        services.AddSingleton(baseServices.GetRequiredService<ILicenseStatusProvider>());
        foreach (var source in baseServices.GetServices<IDagFeatureSource>())
        {
            services.AddSingleton(source);
        }

        services.AddSingleton<IMetadataV2GraphProvider>(
            new StubMetadataV2GraphProvider(BuildDatasetLayerSnapshot(DatasetLayerId, schemaFields)));
        services.AddSingleton<IFieldMaskSource>(new StubFieldMaskSource(maskedFields));
        return services.BuildServiceProvider();
    }

    private sealed class StubFieldMaskSource(string[] maskedFields) : IFieldMaskSource
    {
        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromResult<ImmutableArray<string>>([.. maskedFields]);
    }

    private sealed class StubMetadataV2GraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }

    private static MetadataV2GraphSnapshot BuildDatasetLayerSnapshot(int layerId, MetadataV2Field[] schemaFields)
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-enrich", Name = "test" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-enrich", Name = "dataset" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            SchemaFields = schemaFields,
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-enrich", Name = "pub" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            LayerIndex = 0,
            IsPrimary = true,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-enrich", Name = "bind" },
            ResourceId = resource.Metadata.Id,
            StorageLayerId = layerId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Services = [service],
            Resources = [resource],
            Publications = [publication],
            StorageBindings = [storageBinding],
        };
        return new MetadataV2GraphSnapshot(graph, "\"test\"", DateTimeOffset.UnixEpoch);
    }
}
