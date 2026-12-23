// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Moq;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class LayerPermanentFilterTests
{
    [UnitTest]
    public void ResolvePermanentFilter_DatasetAndLayerFilters_CombinesWithAndAndShiftsParameters()
    {
        var resource = CreateResource("res-1", new MetadataV2PermanentFilter
        {
            Expression = "status = 'active'",
            Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
        });
        var layer = CreateLayer("pub-1", "res-1", new MetadataV2PermanentFilter
        {
            Expression = "category = 'roads'",
            Language = MetadataV2PermanentFilterLanguages.Cql2Text
        });
        var filters = CreateStubFilterService(resource);

        var combined = LayerReadSecurityResolver.ResolvePermanentFilter(
            new LayerReadSecurityTarget(resource, layer), filters);

        combined.Should().NotBeNull();
        combined!.Sql.Should().Be("(status = @p0) AND (category = @p1)");
        combined.Parameters.Should().Equal("active", "roads");
    }

    [UnitTest]
    public async Task ApplyAsync_DatasetLayerAndRlsFilters_CombinesAllThreeWithAnd()
    {
        var resource = CreateResource("res-1", new MetadataV2PermanentFilter
        {
            Expression = "status = 'active'",
            Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
        });
        var layer = CreateLayer("pub-1", "res-1", new MetadataV2PermanentFilter
        {
            Expression = "category = 'roads'",
            Language = MetadataV2PermanentFilterLanguages.Cql2Text
        });
        var filters = CreateStubFilterService(resource);
        var rls = new Mock<IRowLevelSecurityFilterSource>(MockBehavior.Strict);
        rls.Setup(s => s.ResolveAsync(resource, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SqlFragment("tenant = @p0", ["acme"]));
        var resolver = new LayerReadSecurityResolver(null, filters, rls.Object, null);

        var result = await resolver.ApplyAsync(
            new LayerReadSecurityTarget(resource, layer), new FeatureQuery(), CancellationToken.None);

        result.EnforcedSqlFilter.Should().NotBeNull();
        result.EnforcedSqlFilter!.Sql.Should().Be("((status = @p0) AND (category = @p1)) AND (tenant = @p2)");
        result.EnforcedSqlFilter.Parameters.Should().Equal("active", "roads", "acme");
    }

    [UnitTest]
    public async Task ApplyAsync_MismatchedLayerResource_ThrowsArgumentException()
    {
        var resource = CreateResource("res-1", filter: null);
        var wrongLayer = CreateLayer("pub-2", "res-other", new MetadataV2PermanentFilter
        {
            Expression = "status = 'active'",
            Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
        });
        var resolver = new LayerReadSecurityResolver(null, CreateStubFilterService(resource), null, null);

        var act = () => resolver.ApplyAsync(
            new LayerReadSecurityTarget(resource, wrongLayer), new FeatureQuery(), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [UnitTest]
    public void ResolvePermanentFilter_UnsupportedLayerLanguage_ThrowsInvalidOperationException()
    {
        var resource = CreateResource("res-1", filter: null);
        var layer = CreateLayer("pub-1", "res-1", new MetadataV2PermanentFilter
        {
            Expression = "status = 'active'",
            Language = "unsupported-lang"
        });

        var act = () => LayerReadSecurityResolver.ResolvePermanentFilter(
            new LayerReadSecurityTarget(resource, layer), CreateStubFilterService(resource));

        act.Should().Throw<InvalidOperationException>().WithMessage("*unsupported language*");
    }

    [UnitTest]
    public async Task ApplyAsync_AmbiguousNumericLayerIdWithPublicationFilter_ThrowsResourceAccessDeniedException()
    {
        var resA = CreateResource("res-a", filter: null);
        var resB = CreateResource("res-b", filter: null);
        var graph = new MetadataV2Graph
        {
            Resources = [resA, resB],
            StorageBindings =
            [
                new MetadataV2StorageBinding { Metadata = new() { Id = "b-a", Name = "a" }, ResourceId = "res-a", StorageLayerId = 42 },
                new MetadataV2StorageBinding { Metadata = new() { Id = "b-b", Name = "b" }, ResourceId = "res-b", StorageLayerId = 42 },
            ],
            Publications =
            [
                CreateLayer("pub-a", "res-a", new MetadataV2PermanentFilter
                {
                    Expression = "status = 'active'",
                    Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
                }),
            ],
        };
        var provider = new Mock<IMetadataV2GraphProvider>();
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
        provider.Setup(p => p.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(snapshot));
        var resolver = new LayerReadSecurityResolver(provider.Object, null, null, null);

        var act = () => resolver.ApplyAsync(42, new FeatureQuery(), CancellationToken.None);

        await act.Should().ThrowAsync<ResourceAccessDeniedException>();
    }

    [UnitTest]
    public async Task ApplyAsync_ScopedPublicationFilter_AppliesOnlyToMatchingResource()
    {
        var resource = CreateResource("res-1", new MetadataV2PermanentFilter
        {
            Expression = "status = 'active'",
            Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
        });
        var other = CreateResource("res-2", filter: null);
        var layer = CreateLayer("pub-1", "res-1", new MetadataV2PermanentFilter
        {
            Expression = "category = 'roads'",
            Language = MetadataV2PermanentFilterLanguages.Cql2Text
        });
        var resolver = new LayerReadSecurityResolver(null, CreateStubFilterService(resource), null, null);

        using (LayerDefinitionFilterScope.Push(layer))
        {
            var matched = await resolver.ApplyAsync(resource, new FeatureQuery(), CancellationToken.None);
            matched.EnforcedSqlFilter!.Sql.Should().Be("(status = @p0) AND (category = @p1)");
            matched.EnforcedSqlFilter.Parameters.Should().Equal("active", "roads");

            var unmatched = await resolver.ApplyAsync(other, new FeatureQuery(), CancellationToken.None);
            unmatched.EnforcedSqlFilter.Should().BeNull();
        }

        LayerDefinitionFilterScope.Current.Should().BeNull();
    }

    [UnitTest]
    public async Task ApplyAsync_ReadNamesNoLayer_AppliesTheFilterOfEveryPublishedLayer()
    {
        var resource = CreateResource("res-1", filter: null);
        var resolver = new LayerReadSecurityResolver(
            CreatePublishedGraph(resource), CreateStubFilterService(resource), null, null);

        var byResource = await resolver.ApplyAsync(resource, new FeatureQuery(), CancellationToken.None);
        var byLayerId = await resolver.ApplyAsync(42, new FeatureQuery(), CancellationToken.None);

        byResource.EnforcedSqlFilter!.Sql.Should().Be("(status = @p0) AND (category = @p1)");
        byResource.EnforcedSqlFilter.Parameters.Should().Equal("active", "roads");
        byLayerId.EnforcedSqlFilter!.Sql.Should().Be("(status = @p0) AND (category = @p1)");
    }

    [UnitTest]
    public async Task ApplyAsync_ReadNamesALayer_IgnoresTheFiltersOfItsSiblings()
    {
        var resource = CreateResource("res-1", filter: null);
        var resolver = new LayerReadSecurityResolver(
            CreatePublishedGraph(resource), CreateStubFilterService(resource), null, null);

        using (LayerDefinitionFilterScope.Push(CreateLayer("pub-open", "res-1", filter: null)))
        {
            var applied = await resolver.ApplyAsync(resource, new FeatureQuery(), CancellationToken.None);
            applied.EnforcedSqlFilter.Should().BeNull();
        }
    }

    [UnitTest]
    public async Task EnsureNoUnenforcedPolicyAsync_ReadNamesNoLayer_RejectsUnsupportedProvider()
    {
        var resource = CreateResource("res-1", filter: null);
        var resolver = new LayerReadSecurityResolver(CreatePublishedGraph(resource), null, null, null);

        var act = () => resolver.EnsureNoUnenforcedPolicyAsync("Oracle", 42, resource, true, CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [UnitTest]
    public async Task EnsureNoUnenforcedPolicyAsync_ScopedPublicationFilter_RejectsUnsupportedProvider()
    {
        var resource = CreateResource("res-1", filter: null);
        var layer = CreateLayer("pub-1", "res-1", new MetadataV2PermanentFilter
        {
            Expression = "category = 'roads'",
            Language = MetadataV2PermanentFilterLanguages.Cql2Text
        });
        var resolver = new LayerReadSecurityResolver(null, null, null, null);

        using (LayerDefinitionFilterScope.Push(layer))
        {
            var act = () => resolver.EnsureNoUnenforcedPolicyAsync("DuckDB", 1, resource, true, CancellationToken.None);
            await act.Should().ThrowAsync<NotSupportedException>();
        }
    }

    private static IMetadataV2GraphProvider CreatePublishedGraph(MetadataV2Object resource)
    {
        var graph = new MetadataV2Graph
        {
            Resources = [resource],
            Services = [new MetadataV2Service { Metadata = new() { Id = "svc-1", Name = "svc-1" } }],
            StorageBindings =
            [
                new MetadataV2StorageBinding { Metadata = new() { Id = "b-1", Name = "b-1" }, ResourceId = "res-1", StorageLayerId = 42 },
            ],
            Publications =
            [
                CreateLayer("pub-1", "res-1", new MetadataV2PermanentFilter
                {
                    Expression = "status = 'active'",
                    Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
                }),
                CreateLayer("pub-2", "res-1", new MetadataV2PermanentFilter
                {
                    Expression = "category = 'roads'",
                    Language = MetadataV2PermanentFilterLanguages.Cql2Text
                }),
                CreateLayer("pub-open", "res-1", filter: null),
            ],
        };
        var provider = new Mock<IMetadataV2GraphProvider>();
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
        provider.Setup(p => p.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(snapshot));
        return provider.Object;
    }

    private static MetadataV2Object CreateResource(string id, MetadataV2PermanentFilter? filter)
        => new()
        {
            Metadata = new() { Id = id, Name = id },
            Type = MetadataV2ObjectType.FeatureDataset,
            PermanentFilter = filter,
            SchemaFields =
            [
                new() { Name = "status", Type = MetadataV2FieldType.String },
                new() { Name = "category", Type = MetadataV2FieldType.String },
            ],
        };

    private static MetadataV2Layer CreateLayer(string id, string resourceId, MetadataV2PermanentFilter? filter)
        => new()
        {
            Metadata = new() { Id = id, Name = id },
            ResourceId = resourceId,
            ServiceId = "svc-1",
            PermanentFilter = filter,
        };

    private static IFilterExpressionService CreateStubFilterService(MetadataV2Object resource)
    {
        var filters = new Mock<IFilterExpressionService>();
        var statusExpr = new PropertyReference("status");
        var categoryExpr = new PropertyReference("category");

        filters.Setup(s => s.ParseAndNormalize(FilterLanguage.GeoServicesSql, "status = 'active'", resource))
            .Returns(FilterParseResult.Success(statusExpr));
        filters.Setup(s => s.Translate(statusExpr, resource))
            .Returns(FilterTranslationResult.Success(statusExpr, new SqlFragment("status = @p0", ["active"])));

        filters.Setup(s => s.ParseAndNormalize(FilterLanguage.Cql2Text, "category = 'roads'", resource))
            .Returns(FilterParseResult.Success(categoryExpr));
        filters.Setup(s => s.Translate(categoryExpr, resource))
            .Returns(FilterTranslationResult.Success(categoryExpr, new SqlFragment("category = @p0", ["roads"])));

        return filters.Object;
    }
}
