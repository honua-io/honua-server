// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Federation.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Core.Tests.Features.Federation;

public sealed class FeatureOrderingTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(true, 2, 3)]
    [InlineData(false, 1, 3)]
    public void Apply_ResolvesSchemaFieldCaseAndSortsBeforePaging(bool ascending, long firstId, long secondId)
    {
        var resource = Resource("DisplayName", "OBJECTID");
        var features = ImmutableArray.Create(
            Feature(1, ("DisplayName", "Zulu")),
            Feature(3, ("DisplayName", "Bravo")),
            Feature(2, ("DisplayName", "Alpha")));
        var orderBy = ImmutableArray.Create(new OrderByClause("displayname", ascending));

        var page = FeatureOrdering.Apply(features, new FeatureSort(orderBy, resource), CancellationToken.None).Take(2).ToArray();

        Assert.Equal([firstId, secondId], page.Select(feature => feature.Id));
    }

    [UnitTest]
    public void Apply_PrimaryIdFieldUsesFeatureIdAndNotAttributeValue()
    {
        var resource = Resource("name", "OBJECTID");
        var features = ImmutableArray.Create(
            Feature(20, ("OBJECTID", 1)),
            Feature(10, ("OBJECTID", 999)));

        var ordered = FeatureOrdering.Apply(
            features,
            new FeatureSort([OrderByClause.Asc("objectid")], resource),
            CancellationToken.None);

        Assert.Equal([10L, 20L], ordered.Select(feature => feature.Id));
    }

    [UnitTest]
    public void Compare_ResolvesRequestedFieldAgainstEachResourceSchema()
    {
        var left = Feature(1, ("NAME", "Zulu"));
        var right = Feature(2, ("Name", "Alpha"));
        var clauses = ImmutableArray.Create(OrderByClause.Asc("name"));

        var comparison = FeatureOrdering.Compare(
            left,
            Resource("NAME", "OID"),
            right,
            Resource("Name", "ObjectId"),
            clauses);

        Assert.True(comparison > 0);
    }

    [UnitTest]
    public async Task Apply_WhenTheRequestIsCancelled_StopsComparing()
    {
        using var request = new CancellationTokenSource();
        await request.CancelAsync();
        var sort = new FeatureSort([OrderByClause.Asc("name")], Resource("name", "OBJECTID"));

        Assert.Throws<OperationCanceledException>(
            () => FeatureOrdering.Apply([Feature(1, ("name", "b")), Feature(2, ("name", "a"))], sort, request.Token));
    }

    [UnitTest]
    public void Apply_MaximumNumberOfSortTermsOnASmallThreadStack_SortsTheFeatures()
    {
        var sort = new FeatureSort(
            [.. Enumerable.Repeat(OrderByClause.Asc("name"), RequestedSort.MaxTerms)], Resource("name", "OBJECTID"));

        var ordered = SmallStackThread.Run(() => FeatureOrdering.Apply(
            [Feature(2, ("name", "b")), Feature(1, ("name", "b")), Feature(3, ("name", "a"))], sort, CancellationToken.None));

        Assert.Equal([3L, 1L, 2L], ordered.Select(feature => feature.Id));
    }

    [UnitTest]
    public void Apply_LargeInt64AndUInt64Values_SortWithExactPrecision()
    {
        var resource = NumericResource();

        var longFeatures = ImmutableArray.Create(
            Feature(9007199254740993L, ("rank", 9007199254740993L)),
            Feature(9007199254740992L, ("rank", 9007199254740992L)),
            Feature(9007199254740994L, ("rank", 9007199254740994L)));
        var orderedLongs = FeatureOrdering.Apply(
            longFeatures,
            new FeatureSort([OrderByClause.Asc("OBJECTID")], resource),
            CancellationToken.None);
        Assert.Equal([9007199254740992L, 9007199254740993L, 9007199254740994L], orderedLongs.Select(f => f.Id));

        var ulongFeatures = ImmutableArray.Create(
            Feature(1, ("rank", 18446744073709551615UL)),
            Feature(2, ("rank", 18446744073709551614UL)),
            Feature(3, ("rank", 18446744073709551613UL)));
        var orderedUlongs = FeatureOrdering.Apply(
            ulongFeatures,
            new FeatureSort([OrderByClause.Asc("rank")], resource),
            CancellationToken.None);
        Assert.Equal([3L, 2L, 1L], orderedUlongs.Select(f => f.Id));
    }

    [UnitTest]
    public void Apply_HighPrecisionDecimalAndMixedNumericValues_SortWithExactPrecision()
    {
        var resource = NumericResource();

        var decimalFeatures = ImmutableArray.Create(
            Feature(1, ("amount", 1000000000000000000.000000002m)),
            Feature(2, ("amount", 1000000000000000000.000000001m)),
            Feature(3, ("amount", 1000000000000000000.000000003m)));
        var orderedDecimals = FeatureOrdering.Apply(
            decimalFeatures,
            new FeatureSort([OrderByClause.Asc("amount")], resource),
            CancellationToken.None);
        Assert.Equal([2L, 1L, 3L], orderedDecimals.Select(f => f.Id));

        Assert.True(FederationLocalRefinement.CompareValues(9007199254740992.0, 9007199254740993L, NullOrdering.Default, true) < 0);
        Assert.True(FederationLocalRefinement.CompareValues(double.NaN, 1L, NullOrdering.Default, true) < 0);
        Assert.True(FederationLocalRefinement.CompareValues(1L, double.NaN, NullOrdering.Default, true) > 0);
    }

    private static MetadataV2Object NumericResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "resource-numeric", Name = "numeric" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "OBJECTID", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "rank", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Double },
        ]
    };

    private static MetadataV2Object Resource(string nameField, string idField) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"resource-{nameField}", Name = nameField },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = idField, Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = nameField, Type = MetadataV2FieldType.String }
        ]
    };

    private static Feature Feature(long id, params (string Key, object? Value)[] attributes) => new()
    {
        Id = id,
        Geometry = null,
        Attributes = attributes.ToImmutableDictionary(pair => pair.Key, pair => pair.Value)
    };
}
