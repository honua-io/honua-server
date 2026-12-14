// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Assets;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Assets;

public sealed class AssetProfileActivationValidatorWave3Tests
{
    private const int StorageLayerId = 7;

    [UnitTheory]
    [InlineData(DataProviderNames.SqlServer)]
    [InlineData(DataProviderNames.Oracle)]
    [InlineData(DataProviderNames.Snowflake)]
    [InlineData(DataProviderNames.Databricks)]
    [InlineData(DataProviderNames.MySql)]
    [InlineData(DataProviderNames.GeoServicesRest)]
    [InlineData(DataProviderNames.DuckDb)]
    public async Task ValidateAsync_NonPostgresBoundProvider_UsesCanonicalWhereInsteadOfPostgresSqlFilter(string providerName)
    {
        var routedReader = Substitute.For<IFeatureReader>();
        FeatureQuery? capturedNullQuery = null;
        routedReader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedNullQuery = callInfo.ArgAt<FeatureQuery>(1);
                return Task.FromResult(0L);
            });
        routedReader.QueryStatisticsAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty));

        var (router, target) = BuildRouterAndTarget(providerName, routedReader);
        var filters = Substitute.For<IFilterExpressionService>();
        var validator = new AssetProfileActivationValidator(Substitute.For<IFeatureReader>(), router, filters);

        var errors = await validator.ValidateAsync(
            target,
            new AssetProfileFieldMap { AssetId = "sign_id" },
            CancellationToken.None);

        errors.Should().BeEmpty();
        capturedNullQuery.Should().NotBeNull();
        var nullQuery = capturedNullQuery!.Value;
        nullQuery.Where.Should().Be("sign_id IS NULL");
        nullQuery.SqlFilter.Should().BeNull();
        nullQuery.IncludeNullGeometry.Should().BeTrue();
        filters.DidNotReceiveWithAnyArgs().Translate(default!, default!);
    }

    [UnitTheory]
    [InlineData(DataProviderNames.Postgis)]
    [InlineData(DataProviderNames.PostgreSql)]
    public async Task ValidateAsync_PostgresBoundProvider_TranslatesSqlFilter(string providerName)
    {
        var routedReader = Substitute.For<IFeatureReader>();
        FeatureQuery? capturedNullQuery = null;
        routedReader.CountAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedNullQuery = callInfo.ArgAt<FeatureQuery>(1);
                return Task.FromResult(0L);
            });
        routedReader.QueryStatisticsAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty));

        var (router, target) = BuildRouterAndTarget(providerName, routedReader);
        var sqlFilter = new SqlFragment("(attributes->>'sign_id') IS NULL", []);
        var translator = Substitute.For<ISqlFilterTranslator>();
        translator.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(sqlFilter);
        var filters = new FilterExpressionService(new FilterExpressionTranslator(translator));
        var validator = new AssetProfileActivationValidator(Substitute.For<IFeatureReader>(), router, filters);

        var errors = await validator.ValidateAsync(
            target,
            new AssetProfileFieldMap { AssetId = "sign_id" },
            CancellationToken.None);

        errors.Should().BeEmpty();
        capturedNullQuery.Should().NotBeNull();
        var nullQuery = capturedNullQuery!.Value;
        nullQuery.SqlFilter.Should().BeSameAs(sqlFilter);
        nullQuery.Where.Should().BeNull();
        nullQuery.IncludeNullGeometry.Should().BeTrue();
    }

    private static (FeatureProviderQueryRouter Router, FormTargetMetadataResolution Target) BuildRouterAndTarget(
        string providerName,
        IFeatureReader routedReader)
    {
        var connectionId = Guid.NewGuid();
        var dataConnection = new DataConnection
        {
            ConnectionId = connectionId,
            Provider = providerName,
            Name = "bound",
            IsActive = true
        };
        var connectionRegistry = Substitute.For<ISecureConnectionRegistry>();
        connectionRegistry.GetConnectionAsync(connectionId.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DataConnection?>(dataConnection));

        var provider = Substitute.For<IFeatureDataProvider>();
        provider.ProviderName.Returns(providerName);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadOnlyAnalytical);
        provider.Reader.Returns(routedReader);

        var router = new FeatureProviderQueryRouter(
            connectionRegistry,
            new FeatureDataProviderRegistry([provider]),
            DataProviderNames.Postgis);

        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-assets", Name = "assets" } };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-assets", Name = "assets" },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["bind-assets"],
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "sign_id", Type = MetadataV2FieldType.String, Nullable = true }
            ]
        };
        var storageBinding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-assets", Name = "bind-assets" },
            ResourceId = resource.Metadata.Id,
            ConnectionId = connectionId.ToString("D"),
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.assets",
            StorageLayerId = StorageLayerId
        };
        var v2Connection = new MetadataV2Connection
        {
            Metadata = new MetadataV2ObjectMetadata { Id = connectionId.ToString("D"), Name = "bound" },
            Provider = providerName
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-assets", Name = "assets" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = storageBinding.Metadata.Id,
            Identifier = new MetadataV2LayerIdentifier { Value = "0", IsNumeric = true }
        };
        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Resources = [resource],
            Connections = [v2Connection],
            StorageBindings = [storageBinding],
            Services = [service],
            Publications = [publication]
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "test", DateTimeOffset.UtcNow);
        var target = new FormTargetMetadataResolution(service, publication, resource, StorageLayerId)
        {
            Snapshot = snapshot,
            StorageBinding = storageBinding,
            Connection = v2Connection
        };

        return (router, target);
    }
}
