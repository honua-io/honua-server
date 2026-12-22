// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerRound5P2Tests
{
    private const string ServiceId = "test-service";
    private const int LayerId = 0;

    [UnitTest]
    public async Task HandleQueryBinsCore_MixedCaseFieldName_CanonicalizesToSchemaCase()
    {
        var reader = new RecordingFeatureReader();
        var context = BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["bin"] = """{"classificationBin":{"field":"CATEGORY"}}""",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryBinsCore", ServiceId, LayerId, values, context);
        await ExecuteJsonAsync(result, context);

        reader.LastBinDefinition.Should().NotBeNull();
        reader.LastBinDefinition!.Value.Field.Should().Be("category");
    }

    [UnitTest]
    public async Task HandleQueryDateBinsCore_MixedCaseBinFieldName_CanonicalizesToSchemaCase()
    {
        var reader = new RecordingFeatureReader();
        var context = BuildHttpContext(reader, HonuaEdition.Pro);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["binField"] = "OBSERVED_AT",
            ["bin"] = """{"calendarBin":{"unit":"day"}}""",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryDateBinsCore", ServiceId, LayerId, values, context);
        await ExecuteJsonAsync(result, context);

        reader.LastDateBinDefinition.Should().NotBeNull();
        reader.LastDateBinDefinition!.Value.BinField.Should().Be("observed_at");
    }

    [UnitTest]
    public void ParseSpatialAggregationSummaryItem_MixedCaseFieldName_CanonicalizesToSchemaCase()
    {
        var resource = CreateResource();
        var context = BuildHttpContext(new RecordingFeatureReader(), HonuaEdition.Pro);
        using var document = JsonDocument.Parse("""{"id":"byCat","kind":"category","field":"CATEGORY"}""");

        var parseMethod = typeof(FeatureServerEndpoints).GetMethod(
            "ParseSpatialAggregationSummaryItem",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var inputType = parseMethod.GetParameters()[0].ParameterType;
        var input = Activator.CreateInstance(inputType)!;
        inputType.GetProperty("Context")!.SetValue(input, context);
        inputType.GetProperty("Resource")!.SetValue(input, resource);
        inputType.GetProperty("Element")!.SetValue(input, document.RootElement);
        inputType.GetProperty("SeenIds")!.SetValue(input, new HashSet<string>(StringComparer.Ordinal));
        inputType.GetProperty("TotalBucketSubQueries")!.SetValue(input, 0);

        var parsed = parseMethod.Invoke(null, [input])!;
        var definition = (SpatialAggregationSummaryDefinition?)parsed.GetType().GetProperty("Definition")!.GetValue(parsed);

        definition.Should().NotBeNull();
        definition!.Value.Field.Should().Be("category");
    }

    [UnitTest]
    public void TryParseSpatialAggregationGroupBy_MixedCaseFieldName_CanonicalizesToSchemaCase()
    {
        var resource = CreateResource();
        var context = BuildHttpContext(new RecordingFeatureReader(), HonuaEdition.Pro);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["groupBy"] = """[{"field":"CATEGORY"}]"""
        };

        var method = typeof(FeatureServerEndpoints).GetMethod(
            "TryParseSpatialAggregationGroupBy",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [context, values, resource, null, null];

        var ok = (bool)method.Invoke(null, args)!;

        ok.Should().BeTrue();
        var groupByArray = (System.Collections.IEnumerable)args[3]!;
        var first = groupByArray.Cast<object>().Single();
        first.GetType().GetProperty("Field")!.GetValue(first).Should().Be("category");
    }

    [UnitTest]
    public void TryParseBinDefinition_DateBinFixedBinOrigin_PreservesOrigin()
    {
        const long originMs = 1_704_067_200_000L; // 2024-01-01T00:00:00Z
        var method = typeof(FeatureServerEndpoints).GetMethod(
            "TryParseBinDefinition",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = ["{\"dateBin\":{\"field\":\"observed_at\",\"fixedBin\":{\"intervalCount\":7,\"intervalUnit\":\"days\",\"origin\":" + originMs + "}}}", default(BinDefinition), null];

        var ok = (bool)method.Invoke(null, args)!;

        ok.Should().BeTrue();
        var binDef = (BinDefinition)args[1]!;
        binDef.DateBin.Should().NotBeNull();
        binDef.DateBin!.Value.FixedIntervalOrigin.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(originMs));
    }

    [UnitTheory]
    [InlineData("""{"calendarBin":{"unit":"day","timezone":"America/New_York"}}""", "timezone")]
    [InlineData("""{"calendarBin":{"unit":"day","offset":3}}""", "offset")]
    public void TryParseDateBin_UnsupportedCalendarBinMembers_ReturnsFalse(string binJson, string expectedMember)
    {
        var ok = FeatureServerEndpoints.TryParseDateBin(binJson, "observed_at", out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace().And.Contain(expectedMember);
    }

    [UnitTheory]
    [InlineData("""{"dateBin":{"field":"observed_at","calendarBin":{"unit":"day","timezone":"America/New_York"}}}""", "timezone")]
    [InlineData("""{"dateBin":{"field":"observed_at","calendarBin":{"unit":"day","offset":3}}}""", "offset")]
    [InlineData("""{"dateBin":{"field":"observed_at","fixedBin":{"intervalCount":7,"intervalUnit":"days","origin":"bad"}}}""", "origin")]
    public void TryParseBinDefinition_UnsupportedOrInvalidDateBinMembers_ReturnsFalse(string binJson, string expectedMember)
    {
        var method = typeof(FeatureServerEndpoints).GetMethod(
            "TryParseBinDefinition",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [binJson, default(BinDefinition), null];

        var ok = (bool)method.Invoke(null, args)!;

        ok.Should().BeFalse();
        ((string?)args[2]).Should().NotBeNullOrWhiteSpace().And.Contain(expectedMember);
    }

    [UnitTest]
    public void TryParseDateBin_CalendarBinUtcTimezone_Succeeds()
    {
        var ok = FeatureServerEndpoints.TryParseDateBin(
            """{"calendarBin":{"unit":"day","timezone":"UTC"}}""",
            "observed_at",
            out var dateBin,
            out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        dateBin.CalendarUnit.Should().Be("day");
    }

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnExtentOnlyTrue_ReturnsBadRequest()
    {
        var reader = new RecordingFeatureReader();
        var context = BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = """{"groupByFields":"category","topCount":2,"orderByFields":"objectid desc"}""",
            ["returnExtentOnly"] = "true",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", ServiceId, LayerId, values, context);
        using var document = await ExecuteJsonAsync(result, context);

        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        document.RootElement.GetProperty("error").GetProperty("details").EnumerateArray()
            .Select(item => item.GetString())
            .Should().Contain(detail => detail != null && detail.Contains("returnExtentOnly", StringComparison.OrdinalIgnoreCase));
        reader.QueryTopFeaturesCalled.Should().BeFalse();
    }

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnExtentOnlyFalse_Succeeds()
    {
        var reader = new RecordingFeatureReader();
        var context = BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = """{"groupByFields":"category","topCount":2,"orderByFields":"objectid desc"}""",
            ["returnExtentOnly"] = "false",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", ServiceId, LayerId, values, context);
        using var document = await ExecuteJsonAsync(result, context);

        document.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        reader.QueryTopFeaturesCalled.Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnCountOnly_UsesCountReaderWithoutMaterializingFeatures()
    {
        var reader = new RecordingCountCapableFeatureReader { TopCountResult = 42 };
        var context = BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = """{"groupByFields":"category","topCount":2,"orderByFields":"objectid desc"}""",
            ["returnCountOnly"] = "true",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", ServiceId, LayerId, values, context);
        using var document = await ExecuteJsonAsync(result, context);

        reader.CountTopFeaturesCalled.Should().BeTrue();
        reader.QueryTopFeaturesCalled.Should().BeFalse();
        reader.LastCountQuery.Should().NotBeNull();
        reader.LastCountQuery!.Value.ExcludeGeometry.Should().BeTrue();
        reader.LastCountQuery.Value.OutFields.Should().NotBeNull();
        reader.LastCountQuery.Value.OutFields!.Value.Should().BeEmpty();
        document.RootElement.GetProperty("count").GetInt64().Should().Be(42);
    }

    [UnitTest]
    public async Task HandleQueryTopFeaturesCore_ReturnIdsOnly_CapsLimitAndOmitsGeometry()
    {
        var reader = new RecordingFeatureReader
        {
            TopFeaturesHandler = query => QueryResult<Feature>.Create(
                100_001,
                [.. Enumerable.Range(1, 100_001).Select(id => Feature.Create(id, geometry: null))])
        };
        var context = BuildHttpContext(reader);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["topFilter"] = """{"groupByFields":"category","topCount":2,"orderByFields":"objectid desc"}""",
            ["returnIdsOnly"] = "true",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryTopFeaturesCore", ServiceId, LayerId, values, context);
        using var document = await ExecuteJsonAsync(result, context);

        reader.LastTopQuery.Should().NotBeNull();
        reader.LastTopQuery!.Value.Limit.Should().Be(100_001);
        reader.LastTopQuery.Value.ExcludeGeometry.Should().BeTrue();
        reader.LastTopQuery.Value.OutFields.Should().NotBeNull();
        reader.LastTopQuery.Value.OutFields!.Value.Should().BeEmpty();
        document.RootElement.GetProperty("objectIds").GetArrayLength().Should().Be(100_000);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleQueryH3Core_RowsExceedMaxCells_TrimsAndSetsExceededTransferLimit()
    {
        const int maxCells = 3;
        var reader = new RecordingFeatureReader
        {
            H3Rows = [.. Enumerable.Range(1, maxCells + 1).Select(i =>
                (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["cellIndex"] = $"cell-{i}",
                    ["count"] = i
                })]
        };
        var context = BuildHttpContext(reader, HonuaEdition.Pro, maxH3CellsPerQuery: maxCells);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["resolution"] = "7",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryH3Core", ServiceId, LayerId, values, context);
        using var document = await ExecuteJsonAsync(result, context);

        reader.LastH3Query.Should().NotBeNull();
        reader.LastH3Query!.Value.MaxCells.Should().Be(maxCells + 1);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(maxCells);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleQueryH3Core_RowsWithinMaxCells_ReportsNotExceeded()
    {
        const int maxCells = 3;
        var reader = new RecordingFeatureReader
        {
            H3Rows = [.. Enumerable.Range(1, maxCells).Select(i =>
                (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["cellIndex"] = $"cell-{i}",
                    ["count"] = i
                })]
        };
        var context = BuildHttpContext(reader, HonuaEdition.Pro, maxH3CellsPerQuery: maxCells);
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["resolution"] = "7",
            ["f"] = "json"
        };

        var result = await InvokeCoreHandlerAsync("HandleQueryH3Core", ServiceId, LayerId, values, context);
        using var document = await ExecuteJsonAsync(result, context);

        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(maxCells);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeFalse();
    }

    private static Task<IResult> InvokeCoreHandlerAsync(
        string methodName,
        string serviceId,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        HttpContext context)
    {
        var method = typeof(FeatureServerEndpoints).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)!;
        return (Task<IResult>)method.Invoke(null, [serviceId, layerId, values, context])!;
    }

    private static async Task<JsonDocument> ExecuteJsonAsync(IResult result, HttpContext context)
    {
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    private static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "points" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Nullable = true }
            ]
        };

    private static DefaultHttpContext BuildHttpContext(
        IFeatureReader reader,
        HonuaEdition edition = HonuaEdition.Community,
        int maxH3CellsPerQuery = 1000)
    {
        var resource = CreateResource();
        var allowAnonymous = new Honua.Core.Features.Security.Domain.AccessPolicy { AllowAnonymous = true };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-1", ServiceId, protocols: ["FeatureServer"], accessPolicy: allowAnonymous)
            .AddResource("res-1", "points", fields: [.. resource.SchemaFields], accessPolicy: allowAnonymous)
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: LayerId)
            .Build();
        var snapshot = new MetadataV2GraphSnapshot(graph, "\"etag\"", DateTimeOffset.UtcNow);
        var service = graph.Services[0];
        var publication = graph.Publications[0];
        var resolvedResource = graph.Resources[0];

        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var resourceValidator = Substitute.For<IResourceValidator>();
        var triple = new MetadataV2ServiceLayerTriple(service, publication, resolvedResource) { Snapshot = snapshot };
        resourceValidator.ValidateServiceLayerV2Async(
            ServiceId,
            LayerId,
            Arg.Any<CancellationToken>()).Returns(
            ResourceValidationResult.Success(triple, snapshot));
        resourceValidator.ValidateServiceLayerV2Async(
            ServiceId,
            LayerId,
            Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(
            ResourceValidationResult.Success(triple, snapshot));

        var licenseProvider = Substitute.For<ILicenseStatusProvider>();
        licenseProvider.GetCurrentStatus().Returns(
            new LicenseStatus(edition, IsValid: true, ExpiresAt: null, LicensedTo: "test"));

        var h3Checker = Substitute.For<IH3CapabilityChecker>();
        h3Checker.IsH3AvailableAsync(Arg.Any<CancellationToken>()).Returns(true);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(snapshotProvider);
        services.AddSingleton(resourceValidator);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(licenseProvider);
        services.AddSingleton(h3Checker);
        services.AddSingleton(reader);
        services.AddSingleton(Options.Create(new LimitsOptions
        {
            Query = new QueryLimits { MaxH3CellsPerQuery = maxH3CellsPerQuery }
        }));

        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
        context.Request.Path = $"/rest/services/{ServiceId}/FeatureServer/{LayerId}/query";
        return context;
    }

    private class RecordingFeatureReader : IFeatureReader
    {
        public BinDefinition? LastBinDefinition { get; private set; }
        public DateBinDefinition? LastDateBinDefinition { get; private set; }
        public FeatureQuery? LastTopQuery { get; private set; }
        public H3AggregationQuery? LastH3Query { get; private set; }
        public bool QueryTopFeaturesCalled { get; private set; }
        public Func<FeatureQuery, QueryResult<Feature>>? TopFeaturesHandler { get; init; }
        public ImmutableArray<IReadOnlyDictionary<string, object?>> H3Rows { get; init; } = [];

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
            int layerId, FeatureQuery query, BinDefinition binDefinition, CancellationToken cancellationToken = default)
        {
            LastBinDefinition = binDefinition;
            return Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty);
        }

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
            int layerId, FeatureQuery query, DateBinDefinition dateBin, CancellationToken cancellationToken = default)
        {
            LastDateBinDefinition = dateBin;
            return Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty);
        }

        public Task<QueryResult<Feature>> QueryTopFeaturesAsync(
            int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        {
            QueryTopFeaturesCalled = true;
            LastTopQuery = query;
            return Task.FromResult(TopFeaturesHandler is not null ? TopFeaturesHandler(query) : QueryResult<Feature>.Empty());
        }

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
            int layerId, FeatureQuery query, H3AggregationQuery h3Query, CancellationToken cancellationToken = default)
        {
            LastH3Query = h3Query;
            return Task.FromResult(H3Rows);
        }

        public Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<TemporalExtentResult?> GetTemporalExtentAsync(int layerId, string fieldName, TemporalPropertyType propertyType, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingCountCapableFeatureReader : RecordingFeatureReader, ITopFeaturesCountReader
    {
        public bool CountTopFeaturesCalled { get; private set; }
        public FeatureQuery? LastCountQuery { get; private set; }
        public long TopCountResult { get; init; }

        public Task<long> CountTopFeaturesAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        {
            CountTopFeaturesCalled = true;
            LastCountQuery = query;
            return Task.FromResult(TopCountResult);
        }
    }
}
