// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Unit")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class LayerValidationPublishedFilterTests
{
    private const int StorageLayerId = 9101;

    [UnitTest]
    public async Task ValidateLayerAsync_WithInvalidPublishedLayerPermanentFilter_ReportsPublishedLayerFilterError()
    {
        var filters = Substitute.For<IFilterExpressionService>();
        filters.ParseAndNormalize(FilterLanguage.GeoServicesSql, "missing_col = 'x'", Arg.Any<MetadataV2Object>())
            .Returns(FilterParseResult.Failure("Unknown field 'missing_col'."));
        var service = CreateService(
            new MetadataV2PermanentFilter
            {
                Expression = "missing_col = 'x'",
                Language = MetadataV2PermanentFilterLanguages.GeoServicesSql,
            },
            filters);

        var result = await service.ValidateLayerAsync(StorageLayerId, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Resource!.IsValid.Should().BeFalse();
        result.Resource.Checks.Should().Contain(check =>
            check.Code == LayerValidationService.PublishedLayerPermanentFilterCheckCode &&
            check.Severity == "error" &&
            check.Expected == "missing_col = 'x'" &&
            check.Message.Contains("pub-filtered", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task ValidateLayerAsync_WithUnsupportedPublishedLayerFilterLanguage_ReportsPublishedLayerFilterError()
    {
        var filters = Substitute.For<IFilterExpressionService>();
        var service = CreateService(
            new MetadataV2PermanentFilter
            {
                Expression = "status = 'open'",
                Language = "unknown-lang",
            },
            filters);

        var result = await service.ValidateLayerAsync(StorageLayerId, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Resource!.IsValid.Should().BeFalse();
        result.Resource.Checks.Should().Contain(check =>
            check.Code == LayerValidationService.PublishedLayerPermanentFilterCheckCode &&
            check.Severity == "error" &&
            check.Actual == "unknown-lang" &&
            check.Message.Contains("pub-filtered", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task ValidateLayerAsync_WithValidPublishedLayerPermanentFilter_ReportsPublishedLayerFilterPass()
    {
        var parsed = new PropertyReference("status");
        var filters = Substitute.For<IFilterExpressionService>();
        filters.ParseAndNormalize(FilterLanguage.Cql2Text, "status = 'open'", Arg.Any<MetadataV2Object>())
            .Returns(FilterParseResult.Success(parsed));
        filters.Translate(parsed, Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(parsed, new SqlFragment("status = @p0", ["open"])));
        var service = CreateService(
            new MetadataV2PermanentFilter
            {
                Expression = "status = 'open'",
                Language = MetadataV2PermanentFilterLanguages.Cql2Text,
            },
            filters);

        var result = await service.ValidateLayerAsync(StorageLayerId, CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.Resource!.Checks.Should().Contain(check =>
            check.Code == LayerValidationService.PublishedLayerPermanentFilterCheckCode &&
            check.Severity == "pass" &&
            check.Expected == "status = 'open'" &&
            check.Actual == MetadataV2PermanentFilterLanguages.Cql2Text);
    }

    private static LayerValidationService CreateService(
        MetadataV2PermanentFilter publishedFilter,
        IFilterExpressionService filters)
    {
        var graph = BuildGraph(publishedFilter);
        var discovery = Substitute.For<ITableDiscoveryService>();
        discovery.DiscoverTableAsync(
                Arg.Any<DbConnection>(),
                Arg.Any<TableDiscoveryLookup>(),
                Arg.Any<CancellationToken>())
            .Returns(new TableInfo { Schema = "public", Table = "assets" });

        return new LayerValidationService(
            new LayerValidationDependencies(
                discovery,
                Substitute.For<IAdoNetDatabaseConnectionProvider>()),
            filters,
            new TestMetadataV2GraphProvider(graph));
    }

    private static MetadataV2Graph BuildGraph(MetadataV2PermanentFilter publishedFilter)
    {
        var resource = CreateResource();
        var serviceDef = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-val-pub", Name = "assets-svc" },
            Protocols = [ServiceProtocols.FeatureServer],
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-filtered", Name = "assets-open" },
            ServiceId = serviceDef.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            LayerIndex = 0,
            PermanentFilter = publishedFilter,
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-val-pub", Name = "bind-val-pub" },
            ResourceId = resource.Metadata.Id,
            StorageLayerId = StorageLayerId,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.assets",
        };
        return new MetadataV2Graph
        {
            Services = [serviceDef],
            Resources = [resource],
            Publications = [publication],
            StorageBindings = [binding],
        };
    }

    private static MetadataV2Object CreateResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-val-pub", Name = "assets" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Nullable = true },
        ],
    };
}
