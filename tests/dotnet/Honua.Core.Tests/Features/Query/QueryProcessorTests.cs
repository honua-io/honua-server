// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Core.Tests.Features.Query;

public sealed class QueryProcessorTests
{
    private readonly QueryProcessor _processor;
    private readonly MetadataV2Object _resource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res.test", Name = "test" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReference = MetadataV2SpatialReference.Wgs84
        },
        SchemaFields =
        [
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
        ]
    };

    public QueryProcessorTests()
    {
        var filterTranslator = new Mock<IFilterExpressionTranslator>(MockBehavior.Strict);
        var featureReader = new Mock<IFeatureReader>(MockBehavior.Strict);

        _processor = new QueryProcessor(
            filterTranslator.Object,
            featureReader.Object,
            NullLogger<QueryProcessor>.Instance);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("javascript:alert('xss')")]
    [InlineData("<script>alert('xss')</script>")]
    [InlineData("<img src=x onerror=alert('xss')>")]
    public void ValidateQuery_InvalidOutFields_SanitizesReflectedFieldNames(string payload)
    {
        var query = new UnifiedQuery
        {
            OutFields = ImmutableArray.Create(payload)
        };

        var result = _processor.ValidateQuery(query, _resource);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("Unknown fields:");
        result.ErrorMessage.Should().NotContain("javascript:");
        result.ErrorMessage.Should().NotContain("<script>");
        result.ErrorMessage.Should().NotContain("onerror=");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("javascript:alert('xss')")]
    [InlineData("<svg onload=alert('xss')>")]
    public void ValidateQuery_InvalidOrderByFields_SanitizesReflectedFieldNames(string payload)
    {
        var query = new UnifiedQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause(payload))
        };

        var result = _processor.ValidateQuery(query, _resource);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("Unknown order by fields:");
        result.ErrorMessage.Should().NotContain("javascript:");
        result.ErrorMessage.Should().NotContain("<svg");
        result.ErrorMessage.Should().NotContain("onload=");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildCacheKey_FilterParametersWithDelimiter_DoNotCollide()
    {
        var firstQuery = UnifiedQuery.WithFilter(QueryFilter.FromSql(
            new SqlFragment("name IN (@p0, @p1)", ["a,b", "c"])));
        var secondQuery = UnifiedQuery.WithFilter(QueryFilter.FromSql(
            new SqlFragment("name IN (@p0, @p1)", ["a", "b,c"])));

        var firstKey = _processor.BuildCacheKey(firstQuery, _resource, "test");
        var secondKey = _processor.BuildCacheKey(secondQuery, _resource, "test");

        firstKey.Should().NotBe(secondKey);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildCacheKey_ResultAffectingExtensions_DoNotCollide()
    {
        var firstQuery = new UnifiedQuery
        {
            Extensions = ImmutableDictionary<string, object>.Empty.Add("includeNullGeometry", false)
        };
        var secondQuery = firstQuery with
        {
            Extensions = ImmutableDictionary<string, object>.Empty.Add("includeNullGeometry", true)
        };

        var firstKey = _processor.BuildCacheKey(firstQuery, _resource, "OGC-API-Features");
        var secondKey = _processor.BuildCacheKey(secondQuery, _resource, "OGC-API-Features");

        firstKey.Should().NotBe(secondKey);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildCacheKey_ResultAffectingHints_DoNotCollide()
    {
        var firstQuery = new UnifiedQuery
        {
            Hints = QueryHints.Create(preferStreaming: false)
        };
        var secondQuery = firstQuery with
        {
            Hints = QueryHints.Create(preferStreaming: true)
        };

        var firstKey = _processor.BuildCacheKey(firstQuery, _resource, "OGC-API-Features");
        var secondKey = _processor.BuildCacheKey(secondQuery, _resource, "OGC-API-Features");

        firstKey.Should().NotBe(secondKey);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildCacheKey_TemporalFilterEndPropertyName_DoesNotCollide()
    {
        // EndPropertyName changes the SQL predicate from instant filtering on
        // PropertyName alone to interval intersection over [PropertyName,
        // COALESCE(EndPropertyName, PropertyName)]. Two filters that
        // differ only by EndPropertyName produce different result sets, so
        // the cache key must distinguish them; otherwise an interval-style
        // request would collide with the instant-style cache entry.
        var instantStart = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var instantEnd = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero);

        var instantFilterQuery = new UnifiedQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "start_time",
                PropertyType = TemporalPropertyType.DateTime,
                Start = instantStart,
                End = instantEnd
            }
        };

        var intervalFilterQuery = instantFilterQuery with
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "start_time",
                PropertyType = TemporalPropertyType.DateTime,
                EndPropertyName = "end_time",
                Start = instantStart,
                End = instantEnd
            }
        };

        var instantKey = _processor.BuildCacheKey(instantFilterQuery, _resource, "test");
        var intervalKey = _processor.BuildCacheKey(intervalFilterQuery, _resource, "test");

        instantKey.Should().NotBe(intervalKey);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ToFeatureQuery_IncludeNullGeometryExtension_PropagatesToFeatureQuery()
    {
        var query = new UnifiedQuery
        {
            Extensions = ImmutableDictionary<string, object>.Empty.Add("includeNullGeometry", true)
        };

        var featureQuery = _processor.ToFeatureQuery(query, _resource);

        featureQuery.IncludeNullGeometry.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ToFeatureQuery_OutFields_ProjectsCanonicalSchemaName()
    {
        var query = new UnifiedQuery
        {
            OutFields = ImmutableArray.Create("Name")
        };

        var featureQuery = _processor.ToFeatureQuery(query, _resource);

        featureQuery.OutFields.Should().NotBeNull();
        featureQuery.OutFields!.Value.Should().ContainSingle().Which.Should().Be("name");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ValidateQuery_UnknownOutField_IsRejected()
    {
        var query = new UnifiedQuery
        {
            OutFields = ImmutableArray.Create("Missing")
        };

        var result = _processor.ValidateQuery(query, _resource);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("Unknown fields:");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ValidateQuery_OutFieldCaseVariant_IsAccepted()
    {
        var query = new UnifiedQuery
        {
            OutFields = ImmutableArray.Create("Name")
        };

        _processor.ValidateQuery(query, _resource).IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OptimizeQuery_PagedQueryWithoutOrdering_UsesResourcePrimaryIdForProviderOrdering()
    {
        var resource = _resource with
        {
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "feature_id",
                    Type = MetadataV2FieldType.Integer,
                    Nullable = false,
                    SemanticRoles = ["id.primary"]
                },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
            ]
        };
        var query = new UnifiedQuery { Limit = 2 };

        var optimized = _processor.OptimizeQuery(query, resource);
        var providerQuery = _processor.ToFeatureQuery(optimized, resource);

        providerQuery.OrderBy.Should().NotBeNull();
        providerQuery.OrderBy!.Value.Should().ContainSingle()
            .Which.Should().Be(new OrderByClause("feature_id", ascending: true, MetadataV2FieldType.Integer));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OptimizeQuery_PagedQueryWithConventionalObjectId_PreservesObjectIdOrdering()
    {
        var query = new UnifiedQuery { Limit = 2 };

        var optimized = _processor.OptimizeQuery(query, _resource);
        var providerQuery = _processor.ToFeatureQuery(optimized, _resource);

        var orderBy = providerQuery.OrderBy
            ?? throw new InvalidOperationException("Expected a stable provider order.");
        orderBy.Should().ContainSingle()
            .Which.Field.Should().Be(FieldNames.ObjectId);
        orderBy[0].Ascending.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OptimizeQuery_OutStatisticsWithoutOrdering_DoesNotInjectObjectIdOrder()
    {
        var query = new UnifiedQuery
        {
            Aggregation = new QueryAggregation
            {
                Statistics = ImmutableArray.Create(new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "name_count"
                })
            }
        };

        var optimized = _processor.OptimizeQuery(query, _resource);

        optimized.OrderBy.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OptimizeQuery_GroupByWithoutOrdering_DoesNotInjectObjectIdOrder()
    {
        var query = new UnifiedQuery
        {
            Aggregation = new QueryAggregation
            {
                GroupByFields = ImmutableArray.Create("name")
            }
        };

        var optimized = _processor.OptimizeQuery(query, _resource);

        optimized.OrderBy.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OptimizeQuery_DistinctWithoutOrdering_DoesNotInjectObjectIdOrder()
    {
        var query = new UnifiedQuery
        {
            OutFields = ImmutableArray.Create("name"),
            Aggregation = new QueryAggregation { Distinct = true }
        };

        var optimized = _processor.OptimizeQuery(query, _resource);

        optimized.OrderBy.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OptimizeQuery_DistinctWithExplicitOrdering_PreservesCallerOrdering()
    {
        var explicitOrder = ImmutableArray.Create(new OrderByClause("name", ascending: false, MetadataV2FieldType.String));
        var query = new UnifiedQuery
        {
            OutFields = ImmutableArray.Create("name"),
            OrderBy = explicitOrder,
            Aggregation = new QueryAggregation { Distinct = true }
        };

        var optimized = _processor.OptimizeQuery(query, _resource);

        optimized.OrderBy.Should().NotBeNull();
        optimized.OrderBy!.Value.Should().Equal(explicitOrder);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OptimizeQuery_HiddenNonStandardPrimaryId_FallsBackToObjectIdAndPassesValidation()
    {
        var resource = _resource with
        {
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "parcel_pk",
                    Type = MetadataV2FieldType.Integer,
                    Nullable = false,
                    Hidden = true,
                    SemanticRoles = ["id.primary"]
                },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
            ]
        };

        var optimized = _processor.OptimizeQuery(new UnifiedQuery { Limit = 2 }, resource);
        var validation = _processor.ValidateQuery(optimized, resource);

        validation.IsValid.Should().BeTrue(validation.ErrorMessage);
        optimized.OrderBy.Should().NotBeNull();
        optimized.OrderBy!.Value.Should().ContainSingle()
            .Which.Should().Be(new OrderByClause(FieldNames.ObjectId, ascending: true, MetadataV2FieldType.BigInteger));
    }
}
