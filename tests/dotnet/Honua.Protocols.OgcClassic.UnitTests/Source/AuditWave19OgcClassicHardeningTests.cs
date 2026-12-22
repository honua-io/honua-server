// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Classic.Wms;
using Honua.Protocols.Ogc.Classic.Wmts;
using Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Protocols.OgcClassic.UnitTests;

public sealed class AuditWave19OgcClassicHardeningTests
{
    [UnitTheory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    [InlineData(253_402_300_800_000L)]
    [InlineData(-62_135_596_800_001L)]
    public void TryConvertWmsTemporalValue_OutOfRangeUnixMilliseconds_ReturnsFalse(long milliseconds)
    {
        var method = typeof(WmsRequestHandlers).GetMethod(
            "TryConvertWmsTemporalValue",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        var propertyType = method!.GetParameters()[1].ParameterType;
        var dateTimeEnum = Enum.Parse(propertyType, "DateTime");
        var args = new object?[] { milliseconds, dateTimeEnum, default(DateTimeOffset) };

        var ok = (bool)method.Invoke(null, args)!;

        ok.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void TryParseLegendScale_NonFiniteValue_ReturnsFalse(string scaleValue)
    {
        var method = typeof(WmsRequestHandlers).GetMethod(
            "TryParseLegendScale",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["SCALE"] = scaleValue
        });
        var args = new object?[] { query, default(RenderZoom), string.Empty };

        var ok = (bool)method!.Invoke(null, args)!;

        ok.Should().BeFalse();
    }

    [UnitTest]
    public async Task TranslateWmsLayerFilter_WhenTranslationFails_DoesNotLeakTranslatorMessage()
    {
        const string sentinel = "INTERNAL_SQL_COLUMN_SECRET_42";
        var filterService = Substitute.For<IFilterExpressionService>();
        filterService
            .Normalize(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.ArgAt<FilterExpression>(0));
        filterService
            .Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Failure(sentinel));

        var resource = CreateVectorResource();
        var context = CreateHttpContext();

        var (filter, error) = WmsRequestHandlers.TranslateWmsLayerFilter(
            context,
            filterService,
            resource,
            """<fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0"><fes:PropertyIsEqualTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>a</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>""");

        filter.Should().BeNull();
        error.Should().NotBeNull();
        var body = await ExecuteResultBodyAsync(error!, context);
        body.Should().NotContain(sentinel);
        body.Should().Contain("Invalid FILTER expression.");
    }

    [UnitTest]
    public async Task HandleGetPropertyValueAsync_CallerCancelled_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider
            .GetCurrentAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(_ =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            });

        var handler = CreateWfsHandlerWithGraph(graphProvider);
        var context = new DefaultHttpContext { RequestAborted = cts.Token };

        Func<Task> act = () => handler.HandleGetPropertyValueAsync(
            context,
            typeNames: "svc:parcels",
            valueReference: "name",
            valueReferenceSpecified: true,
            outputFormat: null,
            count: null,
            startIndex: null,
            sortBy: null,
            bbox: null,
            filter: null,
            resourceId: null,
            srsName: null,
            resultType: null,
            cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task HandleLegacyGetFeatureAsync_CallerCancelled_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider
            .GetCurrentAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(_ =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            });

        var handler = CreateWfsHandlerWithGraph(graphProvider);
        var context = new DefaultHttpContext { RequestAborted = cts.Token };

        Func<Task> act = () => handler.HandleLegacyGetFeatureAsync(
            context,
            version: "1.1.0",
            typeNames: "svc:parcels",
            outputFormat: null,
            maxFeatures: null,
            sortBy: null,
            bbox: null,
            filter: null,
            featureId: null,
            propertyName: null,
            srsName: null,
            resultType: null,
            cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public void SampleCircularArc_HugeFiniteCoordinates_DoesNotEmitNaNCoordinates()
    {
        var method = typeof(Wfs20Handler).GetMethod(
            "SampleCircularArc",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        var coords = (Coordinate[])method!.Invoke(
            null,
            [new Coordinate(5e153, 0d), new Coordinate(0d, 5e153), new Coordinate(-5e153, 0d), false])!;

        coords.Should().NotBeEmpty();
        coords.Should().OnlyContain(c => double.IsFinite(c.X) && double.IsFinite(c.Y));
    }

    [UnitTest]
    public void WmtsTileMatrixBound_LongMatrixExceedingIntMax_DoesNotWrapToNegative()
    {
        var method = typeof(WmtsRequestHandlers).GetMethod(
            "MaxValidTileIndex",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull("custom grid MatrixHeight/MatrixWidth are long and must not be narrowed to int");

        const long matrixSize = (long)int.MaxValue + 2L;
        var maxIndex = (long)method!.Invoke(null, [matrixSize])!;

        maxIndex.Should().Be((long)int.MaxValue + 1L);
    }

    [UnitTest]
    public void ResolveValueReference_SourceAttributeNamedObjectIdWithSeparatePrimaryKey_ReadsAttribute()
    {
        var graph = new Honua.TestKit.Infrastructure.TestMetadataV2GraphBuilder()
            .AddService("svc-obj", "test-service")
            .AddResource(
                "res-obj",
                "assets",
                fields:
                [
                    new MetadataV2Field { Name = "gid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = true }
                ])
            .AddPublication("pub-obj", "svc-obj", "res-obj", layerIndex: 0)
            .Build();
        var resource = graph.Resources[0];
        var publication = graph.Publications[0];
        var snapshot = new MetadataV2GraphSnapshot(graph, "\"etag\"", DateTimeOffset.UtcNow);
        var descriptorType = typeof(Wfs20Handler).GetNestedType(
            "WfsFeatureTypeDescriptor",
            BindingFlags.NonPublic);
        descriptorType.Should().NotBeNull();
        var descriptor = Activator.CreateInstance(
            descriptorType!,
            resource,
            publication,
            null,
            0,
            "honua:assets",
            "assets",
            "honua",
            "http://honua.io/test",
            snapshot)!;

        var resolveMethod = typeof(Wfs20Handler).GetMethod(
            "ResolveValueReference",
            BindingFlags.NonPublic | BindingFlags.Static);
        var extractMethod = typeof(Wfs20Handler).GetMethod(
            "ExtractValue",
            BindingFlags.NonPublic | BindingFlags.Static);
        resolveMethod.Should().NotBeNull();
        extractMethod.Should().NotBeNull();

        var resolved = resolveMethod!.Invoke(null, [descriptor, "objectid"])!;
        resolved.GetType().GetProperty("IsFeatureId")!.GetValue(resolved).Should().Be(false);
        resolved.GetType().GetProperty("CanonicalName")!.GetValue(resolved).Should().Be("objectid");

        var feature = Honua.Core.Features.FeatureStore.Domain.Feature.Create(
            id: 7L,
            geometry: null,
            attributes: ImmutableDictionary<string, object?>.Empty.Add("objectid", 4242));
        var value = extractMethod!.Invoke(null, [feature, resolved]);
        value.Should().Be(4242);
    }

    private static Wfs20Handler CreateWfsHandlerWithGraph(IMetadataV2GraphProvider graphProvider)
    {
        var queryServices = new Wfs20QueryServices(
            Substitute.For<IFeatureReader>(),
            graphProvider,
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            Substitute.For<IQueryProcessor>(),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        return Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
    }

    private static MetadataV2Object CreateVectorResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true }
            ]
        };

    private static DefaultHttpContext CreateHttpContext()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
    }

    private static async Task<string> ExecuteResultBodyAsync(IResult result, HttpContext context)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }
}
