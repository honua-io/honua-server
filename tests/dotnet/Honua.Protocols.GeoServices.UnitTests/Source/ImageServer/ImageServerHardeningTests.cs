// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerHardeningTests
{
    private const int LayerId = 1;

    [UnitTest]
    public async Task AuthorizeSecondaryLayerReadAsync_WithoutGraphProvider_ReturnsForbidden()
    {
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/calculateVolume");

        var refusal = await ImageServerCatalogSecurity.AuthorizeSecondaryLayerReadAsync(
            context, secondaryLayerId: 99, CancellationToken.None);

        refusal.Should().NotBeNull();
        await refusal!.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task AuthorizeSecondaryLayerReadAsync_WithoutCatalogResource_ReturnsForbidden()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId);
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/calculateVolume",
            services => services.AddSingleton<IMetadataV2GraphProvider>(graph));

        var refusal = await ImageServerCatalogSecurity.AuthorizeSecondaryLayerReadAsync(
            context, secondaryLayerId: 99, CancellationToken.None);

        refusal.Should().NotBeNull();
        await refusal!.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task GetServiceInfoAsync_OmitsMaskedCatalogFields()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId);
        var rasterStore = Substitute.For<IRasterStore>();
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(1);
        rasterStore.ListRastersAsync(LayerId, Arg.Any<CancellationToken>()).Returns([raster]);
        rasterStore.GetStatisticsAsync(LayerId, raster.Id, Arg.Any<int[]?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns([new RasterStatistics { Band = 1, MinValue = 0, MaxValue = 255, MeanValue = 128, StandardDeviation = 10 }]);

        var masks = CreateMasks("CreatedAt", "Name");
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer", services =>
        {
            services.AddSingleton(masks);
            services.AddSingleton(rasterStore);
            services.AddOptions<ImageServerTileMetadataOptions>();
        });

        var handler = new ImageServerMetadataHandler(
            graph,
            rasterStore,
            Substitute.For<IImageServerMultidimensionalInfoBuilder>(),
            NullLogger<ImageServerMetadataHandler>.Instance);

        using var doc = await ExecuteJsonAsync(context, await handler.GetServiceInfoAsync(context, LayerId));
        var fieldNames = doc.RootElement.GetProperty("fields").EnumerateArray()
            .Select(static f => f.GetProperty("name").GetString()).ToArray();
        fieldNames.Should().NotContain(["CreatedAt", "Name"]).And.Contain("OBJECTID");
    }

    [UnitTest]
    public async Task CatalogReader_NullAcquisitionDate_DoesNotFallBackToCreatedAt()
    {
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(1) with
        {
            Id = 55,
            AcquisitionDate = null,
            CreatedAt = new DateTimeOffset(2025, 4, 1, 0, 0, 0, TimeSpan.Zero),
        };
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryCatalogAsync(LayerId, Arg.Any<RasterCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new RasterCatalogPage { Rasters = [raster], TotalCount = 1 });
        rasterStore.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata>());

        var reader = new ImageServerCatalogReader(rasterStore, new ImageServerCatalogFilterEvaluator());
        var page = await reader.ReadAsync(LayerId, new ImageServerCatalogQuery(), CancellationToken.None);

        page.Items.Should().ContainSingle().Which.AcquisitionDate.Should().BeNull();
    }

    [UnitTest]
    public void CreateTimeExtent_IgnoresRastersWithoutAcquisitionDate()
    {
        var created = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var acquired = new DateTimeOffset(2024, 6, 15, 0, 0, 0, TimeSpan.Zero);
        var withoutDate = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { AcquisitionDate = null, CreatedAt = created };
        var withDate = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { AcquisitionDate = acquired, CreatedAt = created };

        ImageServerMosaicHelpers.CreateTimeExtent([withoutDate]).Should().BeNull();
        ImageServerMosaicHelpers.CreateTimeExtent([withoutDate, withDate])
            .Should().Equal([acquired.ToUnixTimeMilliseconds(), acquired.ToUnixTimeMilliseconds()]);
    }

    [UnitTest]
    public async Task StatisticsBudget_PartitionsKeyByTenantAndRestoresTenantContext()
    {
        using var services = CreateStatisticsServiceProvider();
        var keyA = CreateTenantStatsKey("tenant-a");
        var keyB = CreateTenantStatsKey("tenant-b");
        keyA.Should().NotBe(keyB);

        string? observedTenant = null;
        var request = new ImageServerStatisticsBudget.StatisticsBackfillRequest<RasterStatistics>
        {
            ScopeFactory = services.GetRequiredService<IServiceScopeFactory>(),
            OperationKey = keyA,
            Scope = new ImageServerStatisticsBudget.StatisticsScope
            {
                SchemaName = "shared",
                TenantId = "tenant-a",
                TenantSource = TenantContextSource.Claim,
            },
            Operation = (provider, _) =>
            {
                observedTenant = provider.GetRequiredService<ITenantContext>().TenantId;
                return Task.FromResult<RasterStatistics[]>([]);
            },
            OnBudgetExceeded = () => { },
            Budget = TimeSpan.FromSeconds(5),
        };

        await ImageServerStatisticsBudget.ResolveAsync(request, CancellationToken.None);

        observedTenant.Should().Be("tenant-a");
    }

    private static ServiceProvider CreateStatisticsServiceProvider() => new ServiceCollection()
        .AddScoped<SchemaContext>()
        .AddScoped<ISchemaContext>(p => p.GetRequiredService<SchemaContext>())
        .AddScoped<RequestTenantContext>()
        .AddScoped<ITenantContext>(p => p.GetRequiredService<RequestTenantContext>())
        .BuildServiceProvider();

    private static string CreateTenantStatsKey(string tenantId) =>
        ImageServerStatisticsBudget.CreateStatisticsOperationKey(new ImageServerStatisticsBudget.StatisticsOperationKey
        {
            SchemaName = "shared",
            LayerId = LayerId,
            RasterIds = [10],
            MergeStrategy = RasterMergeStrategy.Newest,
            TenantId = tenantId,
        });

    [UnitTest]
    public void MapRenderingRule_NonNumericArraysAndInvalidNestedRaster_ReturnInvalid()
    {
        var invalidPayloads = new[]
        {
            """{"rasterFunction":"Clip","rasterFunctionArguments":{"ClippingGeometry":{"rings":[[["a",0],[1,0],[1,1],[0,0]]]}}}""",
            """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[["bad",0,0,0]]}}""",
            """{"rasterFunction":"Identity","rasterFunctionArguments":{"Raster":{"rasterFunction":"Stretch","rasterFunctionArguments":"not-an-obj"}}}""",
        };

        foreach (var json in invalidPayloads)
        {
            var document = JsonSerializer.Deserialize(json, ImageServerJsonContext.Default.RasterFunctionDocument)!;
            ImageServerRasterFunctionPlanner.MapRenderingRule(document).Supported.Should().BeFalse();
        }

        const string badStretchStats = """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":5,"Statistics":[["bad",10]]}}""";
        var stretchDoc = JsonSerializer.Deserialize(badStretchStats, ImageServerJsonContext.Default.RasterFunctionDocument)!;
        var mapped = ImageServerRasterFunctionPlanner.MapRenderingRule(stretchDoc);
        mapped.Stretch.Should().NotBeNull();
        mapped.Stretch!.Value.StatisticsMin.Should().BeNull();
        mapped.Stretch.Value.StatisticsMax.Should().BeNull();
    }

    [UnitTest]
    public async Task WmtsFeatureInfoSupport_MissingLayer_ReturnsNotFound()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId);
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/WMTS");
        var query = new WmtsFeatureInfoQuery
        {
            GraphProvider = graph,
            RasterStore = Substitute.For<IRasterStore>(),
            LayerId = 99,
            WorldX = 0,
            WorldY = 0,
            LocationSrid = 4326,
        };

        var missing = await ImageServerWmtsFeatureInfoSupport.ResolvePixelAsync(context, query, CancellationToken.None);

        missing.Error.Should().NotBeNull();
        await missing.Error!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [UnitTest]
    public async Task WmtsFeatureInfoSupport_BadMosaicRule_ReturnsBadRequest()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId);
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/WMTS");
        var query = new WmtsFeatureInfoQuery
        {
            GraphProvider = graph,
            RasterStore = Substitute.For<IRasterStore>(),
            LayerId = LayerId,
            WorldX = 0,
            WorldY = 0,
            LocationSrid = 4326,
            MosaicRule = "{not-json",
        };

        var badRule = await ImageServerWmtsFeatureInfoSupport.ResolvePixelAsync(context, query, CancellationToken.None);

        badRule.Error.Should().NotBeNull();
        await badRule.Error!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task WmtsFeatureInfoSupport_AttributeSort_PassesOrderingToIdentifyMosaic()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId);
        var rasterA = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { Id = 1 };
        var rasterB = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { Id = 2 };
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryRastersAsync(LayerId, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([rasterA, rasterB]);
        rasterStore.IdentifyMosaicAsync(
                LayerId, Arg.Any<long[]>(), Arg.Any<RasterMergeStrategy>(), Arg.Any<double>(), Arg.Any<double>(),
                Arg.Any<int?>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<RasterMosaicOrdering>(),
                Arg.Any<RasterMosaicAttributeSort?>(), Arg.Any<CancellationToken>())
            .Returns(new PixelValueResult { X = 0, Y = 0, HasData = true, BandValues = new Dictionary<int, object?> { [1] = 7.0 } });

        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/WMTS");
        var query = new WmtsFeatureInfoQuery
        {
            GraphProvider = graph,
            RasterStore = rasterStore,
            LayerId = LayerId,
            WorldX = 0,
            WorldY = 0,
            LocationSrid = 4326,
            MosaicRule = """{"mosaicMethod":"esriMosaicAttribute","sortField":"OBJECTID","ascending":true}""",
        };

        var result = await ImageServerWmtsFeatureInfoSupport.ResolvePixelAsync(context, query, CancellationToken.None);

        result.Error.Should().BeNull();
        await rasterStore.Received(1).IdentifyMosaicAsync(
            LayerId,
            Arg.Is<long[]>(ids => ids.SequenceEqual(new[] { 1L, 2L })),
            Arg.Any<RasterMergeStrategy>(),
            0, 0, 4326, null,
            RasterMosaicOrdering.Attribute,
            Arg.Is<RasterMosaicAttributeSort?>(s => s.HasValue && s.Value.Column == "id" && s.Value.Ascending),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task WmtsFeatureInfoSupport_LockRaster_RestrictsToLockedIdAndIgnoresTime()
    {
        var graph = ImageServerTestFixtures.BuildGraphWithLayer(LayerId);
        var rasterA = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { Id = 1 };
        var rasterB = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { Id = 2 };
        RasterSelectionQuery? captured = null;
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryRastersAsync(LayerId, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => { captured = call.Arg<RasterSelectionQuery>(); return [rasterA, rasterB]; });
        rasterStore.IdentifyAsync(LayerId, 2, Arg.Any<double>(), Arg.Any<double>(), 4326, Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new PixelValueResult { X = 0, Y = 0, HasData = true, BandValues = new Dictionary<int, object?> { [1] = 9.0 } });

        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/WMTS");
        var query = new WmtsFeatureInfoQuery
        {
            GraphProvider = graph,
            RasterStore = rasterStore,
            LayerId = LayerId,
            WorldX = 0,
            WorldY = 0,
            LocationSrid = 4326,
            Timestamp = DateTimeOffset.UnixEpoch,
            MosaicRule = """{"mosaicMethod":"esriMosaicLockRaster","lockRasterIds":[2]}""",
        };

        var result = await ImageServerWmtsFeatureInfoSupport.ResolvePixelAsync(context, query, CancellationToken.None);

        result.Error.Should().BeNull();
        captured.Should().NotBeNull();
        captured!.Value.Timestamp.Should().BeNull();
        await rasterStore.Received(1).IdentifyAsync(LayerId, 2, 0, 0, 4326, null, Arg.Any<CancellationToken>());
    }

    private static IFieldMaskSource CreateMasks(params string[] fields)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(fields));
        return masks;
    }

    private static async Task<JsonDocument> ExecuteJsonAsync(DefaultHttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }
}
