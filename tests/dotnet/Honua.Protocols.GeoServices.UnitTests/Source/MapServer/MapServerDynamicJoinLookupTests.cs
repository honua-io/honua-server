// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Protocol(TestProtocols.MapServer)]
public sealed class MapServerDynamicJoinLookupTests
{
    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task BuildAsync_NonObjectIdRightKey_TranslatesInFilterThroughFilterService()
    {
        var rightResource = CreateRightResource();
        var translatedFilter = new SqlFragment("(attributes->>'parcel_code') IN (@p0, @p1)", ["A-1", "B-2"]);
        var filterService = CreateTranslatingFilterService(rightResource, translatedFilter);
        FeatureQuery? capturedQuery = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(99, Arg.Do<FeatureQuery>(q => capturedQuery = q), Arg.Any<CancellationToken>())
            .Returns(SingleRightRow());

        var lookup = await InvokeBuildAsync(reader, rightResource, filterService);

        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.SqlFilter.Should().BeSameAs(translatedFilter);
        filterService.Received(1).Translate(Arg.Any<FilterExpression>(), rightResource);
        AssertFirstMatchOwner(lookup, "A-1", "Alice");
    }

    private static MetadataV2Object CreateRightResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-right", Name = "right_parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "parcel_code", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String },
            ]
        };

    private static IFilterExpressionService CreateTranslatingFilterService(
        MetadataV2Object rightResource,
        SqlFragment translatedFilter)
    {
        var filterService = Substitute.For<IFilterExpressionService>();
        filterService.Translate(Arg.Any<FilterExpression>(), rightResource)
            .Returns(call =>
            {
                var expr = call.Arg<FilterExpression>().Should().BeOfType<BinaryExpression>().Subject;
                expr.Operator.Should().Be(BinaryOperator.In);
                expr.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be("parcel_code");
                return FilterTranslationResult.Success(expr, translatedFilter);
            });
        return filterService;
    }

    private static QueryResult<Feature> SingleRightRow()
        => new()
        {
            Items =
            [
                new Feature
                {
                    Id = 1,
                    Geometry = null,
                    Attributes = ImmutableDictionary<string, object?>.Empty
                        .Add("parcel_code", "A-1")
                        .Add("owner", "Alice")
                }
            ]
        };

    private static async Task<object> InvokeBuildAsync(
        IFeatureReader reader,
        MetadataV2Object rightResource,
        IFilterExpressionService filterService)
    {
        var rightSourceType = typeof(MapServerEndpoints).GetNestedType("DynamicJoinRightSource", BindingFlags.NonPublic)!;
        var requestType = typeof(MapServerEndpoints).GetNestedType("DynamicJoinLookupRequest", BindingFlags.NonPublic)!;
        var lookupType = typeof(MapServerEndpoints).GetNestedType("DynamicJoinLookup", BindingFlags.NonPublic)!;
        var rightSource = Activator.CreateInstance(rightSourceType)!;
        rightSourceType.GetProperty("Reader")!.SetValue(rightSource, reader);
        rightSourceType.GetProperty("StorageLayerId")!.SetValue(rightSource, 99);
        rightSourceType.GetProperty("Resource")!.SetValue(rightSource, rightResource);
        rightSourceType.GetProperty("HiddenFields")!.SetValue(rightSource, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        rightSourceType.GetProperty("KeyField")!.SetValue(rightSource, "parcel_code");
        rightSourceType.GetProperty("FilterService")!.SetValue(rightSource, filterService);
        var request = Activator.CreateInstance(requestType, rightSource, new object?[] { "A-1", "B-2" }, 10)!;
        var task = (Task)lookupType.GetMethod("BuildAsync", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [request, CancellationToken.None])!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static void AssertFirstMatchOwner(object lookup, string key, string expectedOwner)
    {
        var args = new object?[] { key, null };
        var matched = (bool)lookup.GetType().GetMethod("TryGetFirstMatch", BindingFlags.Public | BindingFlags.Instance)!
            .Invoke(lookup, args)!;
        matched.Should().BeTrue();
        ((IReadOnlyDictionary<string, object?>)args[1]!)["owner"].Should().Be(expectedOwner);
    }
}
