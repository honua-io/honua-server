// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Microsoft.Extensions.Options;
using NSubstitute;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Protocols.OData.Services;

namespace Honua.Server.Tests.Features.Protocols.OData;

[global::Xunit.Trait("Tier", "Fast")]
public sealed partial class ODataSearchServiceSqlTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessExpandAsync_GroupsRequestedParentsAndKeepsStampInternal(bool stamped)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var parent = new MetadataV2Object
        {
            Metadata = new() { Id = "parents" },
            Status = active,
            Relationships = [new() { Id = "rel", Name = "Children", RelatedResourceId = "children", OriginField = "join_id", DestinationField = "join_id" }]
        };
        var child = new MetadataV2Object { Metadata = new() { Id = "children" }, Status = active, StorageBindingIds = ["binding"] };
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Resources = [parent, child],
            Services = [new() { Metadata = new() { Id = "service" }, Status = active, Protocols = ["OData"] }],
            Publications = [new() { Metadata = new() { Id = "pub" }, Status = active, ResourceId = "children", ServiceId = "service", LayerIndex = 14, StorageBindingId = "binding" }],
            StorageBindings = [new() { Metadata = new() { Id = "binding" }, Status = active, ResourceId = "children", StorageLayerId = 14 }]
        }, "test", DateTimeOffset.UtcNow));
        var attributes = new Dictionary<string, object?> { ["join_id"] = stamped ? 2055L : 901L, ["name"] = "child" }.ToImmutableDictionary();
        if (stamped)
        {
            attributes = attributes.SetItem(RelatedQuery.OriginObjectIdsAttribute, new long[] { 901, 902, 999 });
        }
        var relationships = Substitute.For<IRelationshipStore>();
        relationships.QueryRelatedAsync(13, Arg.Any<RelatedQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(81, null, attributes)]));
        var service = new ODataSearchService(new ODataSearchDependencies(
            Substitute.For<IFeatureReader>(), relationships, Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), graph, null!,
            Options.Create(new ODataOptions())), null!);

        var result = await service.ProcessExpandAsync(new ODataExpandRequest("Children", parent, [901, 902, 903]) { SourceStorageLayerId = 13 });

        result.Keys.Should().BeEquivalentTo(new long[] { 901, 902, 903 });
        var payload = result[901]["Children"].Should().ContainSingle().Subject.Should().BeOfType<Dictionary<string, object?>>().Subject;
        payload["ObjectId"].Should().Be(81L);
        payload.Should().NotContainKey(RelatedQuery.OriginObjectIdsAttribute);
        result[902]["Children"].Should().HaveCount(stamped ? 1 : 0);
        result[903]["Children"].Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessExpandAsync_StripsHiddenRelatedFields_AndRejectsHiddenExpandSelect()
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var parent = CreateParentResource(active);
        var child = new MetadataV2Object
        {
            Metadata = new() { Id = "children" },
            Status = active,
            StorageBindingIds = ["binding"],
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Hidden = false },
                new MetadataV2Field { Name = "secret_note", Type = MetadataV2FieldType.String, Hidden = true }
            ]
        };
        var attributes = new Dictionary<string, object?>
        {
            ["join_id"] = 901L,
            ["name"] = "visible",
            ["secret_note"] = "confidential"
        }.ToImmutableDictionary();
        var service = CreateExpandService(parent, child, Feature.Create(81, null, attributes));

        var expanded = await service.ProcessExpandAsync(new ODataExpandRequest("Children", parent, [901]) { SourceStorageLayerId = 13 });
        var payload = expanded[901]["Children"].Should().ContainSingle().Subject.Should().BeOfType<Dictionary<string, object?>>().Subject;
        payload.Should().ContainKey("name");
        payload.Should().NotContainKey("secret_note");

        var selectHidden = () => service.ProcessExpandAsync(new ODataExpandRequest("Children($select=secret_note)", parent, [901]) { SourceStorageLayerId = 13 });
        await selectHidden.Should().ThrowAsync<ArgumentException>();
    }

    private static MetadataV2Object CreateParentResource(MetadataV2Status active) => new()
    {
        Metadata = new() { Id = "parents" },
        Status = active,
        Relationships = [new() { Id = "rel", Name = "Children", RelatedResourceId = "children", OriginField = "join_id", DestinationField = "join_id" }]
    };

    private static ODataSearchService CreateExpandService(
        MetadataV2Object parent,
        MetadataV2Object child,
        Feature relatedFeature)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Resources = [parent, child],
            Services = [new() { Metadata = new() { Id = "service" }, Status = active, Protocols = ["OData"] }],
            Publications = [new() { Metadata = new() { Id = "pub" }, Status = active, ResourceId = "children", ServiceId = "service", LayerIndex = 14, StorageBindingId = "binding" }],
            StorageBindings = [new() { Metadata = new() { Id = "binding" }, Status = active, ResourceId = "children", StorageLayerId = 14 }]
        }, "test", DateTimeOffset.UtcNow));
        var relationships = Substitute.For<IRelationshipStore>();
        relationships.QueryRelatedAsync(13, Arg.Any<RelatedQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [relatedFeature]));
        return new ODataSearchService(new ODataSearchDependencies(
            Substitute.For<IFeatureReader>(), relationships, Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), graph, null!,
            Options.Create(new ODataOptions())), null!);
    }

    [Theory]
    [InlineData("NoSuchRelation", "Unknown navigation property")]
    [InlineData("Children($expand=Grandchildren)", "Nested $expand")]
    public async Task ProcessExpandAsync_UnsupportedExpand_IsRejectedEvenWithoutRows(string expand, string message)
    {
        var parent = new MetadataV2Object
        {
            Metadata = new() { Id = "parents" },
            Relationships = [new() { Id = "rel", Name = "Children", RelatedResourceId = "children", OriginField = "join_id", DestinationField = "join_id" }]
        };
        var service = new ODataSearchService(new ODataSearchDependencies(
            Substitute.For<IFeatureReader>(), Substitute.For<IRelationshipStore>(), Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), Substitute.For<IMetadataV2GraphProvider>(), null!,
            Options.Create(new ODataOptions())), null!);

        var act = () => service.ProcessExpandAsync(new ODataExpandRequest(expand, parent, []) { SourceStorageLayerId = 13 });

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain(message);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("Children($select=name)")]
    public async Task ProcessExpandAsync_SupportedExpand_IsAccepted(string expand)
    {
        var parent = new MetadataV2Object
        {
            Metadata = new() { Id = "parents" },
            Relationships = [new() { Id = "rel", Name = "Children", RelatedResourceId = "children", OriginField = "join_id", DestinationField = "join_id" }]
        };
        var service = new ODataSearchService(new ODataSearchDependencies(
            Substitute.For<IFeatureReader>(), Substitute.For<IRelationshipStore>(), Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), Substitute.For<IMetadataV2GraphProvider>(), null!,
            Options.Create(new ODataOptions())), null!);

        var result = await service.ProcessExpandAsync(new ODataExpandRequest(expand, parent, []) { SourceStorageLayerId = 13 });

        result.Should().BeEmpty();
    }

    [Fact]
    public void BuildTextSearchCondition_EscapesFieldNamesWithQuotes()
    {
        var fields = new[]
        {
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "O'Reilly", Type = MetadataV2FieldType.String }
        };

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-test", Name = "Test" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = fields
        };

        var terms = new List<List<(string term, bool isNegated, bool isPhrase)>>
        {
            new() { ("Seattle", false, false) }
        };

        var method = typeof(ODataSearchService).GetMethod(
            "BuildTextSearchCondition",
            BindingFlags.NonPublic | BindingFlags.Static);

        method.Should().NotBeNull();

        var fragment = (SqlFragment)method!.Invoke(null, new object[] { terms, resource })!;

        fragment.Sql.Should().Contain("attributes->>'O''Reilly'");
        fragment.Sql.Should().NotContain("attributes->>'O'Reilly'");
    }

    [Fact]
    public void BuildTextSearchCondition_ExcludesHiddenStringFields()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-hidden-search", Name = "HiddenSearch" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "public_name", Type = MetadataV2FieldType.String, Hidden = false },
                new MetadataV2Field { Name = "hidden_secret", Type = MetadataV2FieldType.String, Hidden = true }
            ]
        };
        var terms = new List<List<(string term, bool isNegated, bool isPhrase)>>
        {
            new() { ("needle", false, false) }
        };
        var method = typeof(ODataSearchService).GetMethod(
            "BuildTextSearchCondition",
            BindingFlags.NonPublic | BindingFlags.Static);

        var fragment = (SqlFragment)method!.Invoke(null, new object[] { terms, resource })!;

        fragment.Sql.Should().Contain("attributes->>'public_name'");
        fragment.Sql.Should().NotContain("hidden_secret");
    }

    [Fact]
    public void BuildTextSearchCondition_SeventeenStringFields_IncludesSeventeenthFieldForPositiveAndNegatedSearch()
    {
        var fields = Enumerable.Range(1, 17)
            .Select(i => new MetadataV2Field { Name = $"field_{i:D2}", Type = MetadataV2FieldType.String })
            .ToArray();
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-17", Name = "Wide" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = fields
        };
        var method = typeof(ODataSearchService).GetMethod(
            "BuildTextSearchCondition",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var positive = (SqlFragment)method.Invoke(null, [new List<List<(string, bool, bool)>> { new() { ("needle", false, false) } }, resource])!;
        var negated = (SqlFragment)method.Invoke(null, [new List<List<(string, bool, bool)>> { new() { ("needle", true, false) } }, resource])!;

        positive.Sql.Should().Contain("attributes->>'field_17'");
        negated.Sql.Should().Contain("NOT (");
        negated.Sql.Should().Contain("attributes->>'field_17'");
    }

    [Fact]
    public async Task HandleSearchAsync_SeventeenStringFields_ExternalProviderSearchesSeventeenthField()
    {
        var captured = new List<FeatureQuery>();
        var service = CreateSeventeenFieldSearchService(captured);

        var positive = await service.HandleSearchAsync(new ODataSearchRequest(1, "needle", "https://example.test"));
        var negated = await service.HandleSearchAsync(new ODataSearchRequest(1, "NOT needle", "https://example.test"));

        captured.Should().HaveCount(2);
        captured[0].TextSearch!.Fields.Should().Contain("field_17");
        positive.Value.Should().ContainSingle();
        negated.Value.Should().BeEmpty();
    }

    private static ODataSearchService CreateSeventeenFieldSearchService(List<FeatureQuery> captured)
    {
        var graph = CreateSeventeenFieldGraph();
        var provider = Substitute.For<IFeatureDataProvider>();
        var externalReader = CreateSeventeenFieldReader(captured);
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        provider.Reader.Returns(externalReader);
        var router = new Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new Honua.Core.Features.FeatureStore.Services.FeatureDataProviderRegistry([provider]));
        var filterService = new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>());
        var adapter = new ODataQueryParameterAdapter(
            filterService,
            Options.Create(new ODataOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ODataQueryParameterAdapter>.Instance);
        var queryProcessor = Substitute.For<Honua.Core.Features.Query.IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<Honua.Core.Features.Query.UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(callInfo => callInfo.ArgAt<Honua.Core.Features.Query.UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<Honua.Core.Features.Query.UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(Honua.Core.Features.Query.QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<Honua.Core.Features.Query.UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(new FeatureQuery { Limit = 10 });
        var queryService = new ODataQueryService(filterService, adapter, queryProcessor);
        return new ODataSearchService(new ODataSearchDependencies(
            Substitute.For<IFeatureReader>(), Substitute.For<IRelationshipStore>(), Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), graph,
            new ODataFeatureProviderResolver(Substitute.For<IFeatureReader>(), Substitute.For<IFeatureWriter>(), router),
            Options.Create(new ODataOptions())), queryService);
    }

    private static IMetadataV2GraphProvider CreateSeventeenFieldGraph()
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var fields = Enumerable.Range(1, 17)
            .Select(i => new MetadataV2Field { Name = $"field_{i:D2}", Type = MetadataV2FieldType.String })
            .ToArray();
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-17", Name = "Wide" },
            Status = active,
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["bind-17"],
            SchemaFields = fields
        };
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Resources = [resource],
            Services = [new() { Metadata = new() { Id = "svc" }, Status = active, Protocols = ["OData"] }],
            Publications = [new() { Metadata = new() { Id = "pub" }, Status = active, ResourceId = "res-17", ServiceId = "svc", LayerIndex = 1, StorageBindingId = "bind-17" }],
            StorageBindings = [new() { Metadata = new() { Id = "bind-17" }, Status = active, ResourceId = "res-17", Locator = "honua.features", StorageLayerId = 1 }]
        }, "etag", DateTimeOffset.UtcNow));
        return graph;
    }

    private static IFeatureReader CreateSeventeenFieldReader(List<FeatureQuery> captured)
    {
        var externalReader = Substitute.For<IFeatureReader>();
        externalReader.QueryAsync(1, Arg.Do<FeatureQuery>(captured.Add), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var q = callInfo.ArgAt<FeatureQuery>(1);
                var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("field_17", "needle"));
                var matches = MatchesTextSearch(feature, q.TextSearch);
                return QueryResult<Feature>.Create(matches ? 1 : 0, matches ? [feature] : []);
            });
        return externalReader;
    }

    private static bool MatchesTextSearch(Feature feature, FeatureTextSearch? search)
    {
        if (search is null)
        {
            return true;
        }

        return search.Groups.Any(group => group.All(term =>
        {
            var matched = search.Fields.Any(field =>
                feature.Attributes.TryGetValue(field, out var val) &&
                val is string text &&
                text.Contains(term.Text, StringComparison.OrdinalIgnoreCase));
            return term.Negated ? !matched : matched;
        }));
    }
}
