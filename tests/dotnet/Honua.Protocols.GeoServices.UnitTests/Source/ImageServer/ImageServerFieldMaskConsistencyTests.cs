// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Features.Tiles;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerFieldMaskConsistencyTests
{
    private const string FeatureInfoQuery =
        "?SERVICE=WMTS&REQUEST=GetFeatureInfo&VERSION=1.0.0&LAYER=1&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=0&TILEROW=0&TILECOL=0&I=128&J=128&INFOFORMAT=application/json";

    private const string TimeFilter = "&TIME=2024-06-15T00:00:00Z";

    private static readonly DateTimeOffset AcquiredOn = new(2024, 6, 15, 0, 0, 0, TimeSpan.Zero);

    private readonly TestMetadataV2GraphProvider _graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
    private readonly IRasterStore _rasterStore = Substitute.For<IRasterStore>();

    public ImageServerFieldMaskConsistencyTests()
    {
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { AcquisitionDate = AcquiredOn };
        _rasterStore.ListRastersAsync(1, Arg.Any<CancellationToken>()).Returns([raster]);
        _rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>()).Returns([raster]);
        _rasterStore.IdentifyAsync(
                1, raster.Id, Arg.Any<double>(), Arg.Any<double>(), Arg.Any<int?>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new PixelValueResult { X = 0, Y = 0, HasData = true, BandValues = new Dictionary<int, object?> { [1] = 42.0 }, Srid = 4326 });
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task WmtsGetFeatureInfo_TimeFilterOnAMaskedAcquisitionDate_AnswersBadRequest()
    {
        using var json = JsonDocument.Parse(await ExecuteWmtsAsync(CreateContext("AcquisitionDate"), FeatureInfoQuery + TimeFilter));

        json.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTheory]
    [InlineData("AcquisitionDate", "")]
    [InlineData("Name", TimeFilter)]
    [Operation(Operations.Identify)]
    public async Task WmtsGetFeatureInfo_RequestWithoutAMaskedField_ReturnsThePixel(string maskedField, string time)
    {
        var body = await ExecuteWmtsAsync(CreateContext(maskedField), FeatureInfoQuery + time);

        body.Should().Contain("42").And.NotContain("\"error\"");
    }

    [UnitTheory]
    [InlineData("AcquisitionDate", 0)]
    [InlineData("Name", 1)]
    [Operation(Operations.GetMetadata)]
    public async Task WmtsGetCapabilities_TimeDimension_IsAdvertisedOnlyToCallersWhoSeeTheAcquisitionDate(string maskedField, int expectedDimensions)
    {
        var context = CreateContext(maskedField);

        var capabilities = await ExecuteWmtsAsync(context, "?SERVICE=WMTS&REQUEST=GetCapabilities");

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        Regex.Count(capabilities, "<Dimension>").Should().Be(expectedDimensions);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public void CatalogTime_AcquisitionDateMasked_KeepsTheStartFieldWithoutAnExtent()
    {
        var time = ResolveCatalogTime("CreatedAt", maskedField: "AcquisitionDate");

        time.StartTimeField.Should().Be("CreatedAt");
        time.TimeExtent.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public void CatalogTime_AcquisitionDateVisible_AdvertisesTheExtent()
    {
        var time = ResolveCatalogTime("AcquisitionDate", maskedField: "Name");

        time.StartTimeField.Should().Be("AcquisitionDate");
        time.TimeExtent.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("AcquisitionDate", JsonValueKind.Null)]
    [InlineData("Name", JsonValueKind.Object)]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetServiceInfo_TimeInfo_IsAdvertisedOnlyToCallersWhoSeeTheAcquisitionDate(string maskedField, JsonValueKind expected)
    {
        var context = CreateContext(maskedField);

        using var json = JsonDocument.Parse(await ExecuteAsync(context, await ServiceInfoAsync(context)));

        json.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        (json.RootElement.TryGetProperty("timeInfo", out var timeInfo) ? timeInfo.ValueKind : JsonValueKind.Null).Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task GetServiceInfo_FieldMaskCannotBeApplied_AnswersForbidden()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).ThrowsAsync(new ResourceAccessDeniedException());
        var context = CreateContext(masks);

        using var json = JsonDocument.Parse(await ExecuteAsync(context, await ServiceInfoAsync(context)));

        json.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTheory]
    [InlineData("OBJECTID", JsonValueKind.Null)]
    [InlineData("Name", JsonValueKind.Number)]
    [Operation(Operations.Query)]
    public async Task GetSamples_RasterId_IsNullWhenTheObjectIdIsMasked(string maskedField, JsonValueKind expected)
    {
        var handler = new ImageServerSamplesHandler(
            _graphProvider,
            _rasterStore,
            new ZarrPointSliceReader(Substitute.For<IZarrStore>(), new ZarrSubsetReader(), []),
            NullLogger<ImageServerSamplesHandler>.Instance);
        var context = CreateContext(maskedField);

        var result = await handler.GetSamplesAsync(
            context, 1, Values(("geometry", """{"x":0,"y":0,"spatialReference":{"wkid":4326}}""")), CancellationToken.None);

        using var json = JsonDocument.Parse(await ExecuteAsync(context, result));
        var sample = json.RootElement.GetProperty("samples")[0];
        var rasterIdKind = sample.TryGetProperty("rasterId", out var rasterId) ? rasterId.ValueKind : JsonValueKind.Null;
        rasterIdKind.Should().Be(expected);
        sample.GetProperty("value").GetString().Should().Be("42");
    }

    [UnitTheory]
    [InlineData("returnIdsOnly", "true")]
    [InlineData("objectIds", "100")]
    [Operation(Operations.Query)]
    public async Task CatalogQuery_ObjectIdRequestWithTheObjectIdMasked_AnswersBadRequest(string parameter, string value)
    {
        using var json = await QueryCatalogAsync("OBJECTID", (parameter, value));

        json.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTheory]
    [InlineData("OBJECTID", "returnCountOnly", "true")]
    [InlineData("Name", "returnIdsOnly", "true")]
    [InlineData("Name", "objectIds", "100")]
    [Operation(Operations.Query)]
    public async Task CatalogQuery_RequestWithoutAMaskedField_IsAnswered(string maskedField, string parameter, string value)
    {
        using var json = await QueryCatalogAsync(maskedField, (parameter, value));

        json.RootElement.TryGetProperty("error", out _).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetCatalogItem_ObjectIdMasked_AnswersBadRequest()
    {
        using var json = await GetCatalogItemAsync("OBJECTID", new ImageServerCatalogReader(_rasterStore, new ImageServerCatalogFilterEvaluator()));

        json.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetCatalogItem_AnotherFieldMasked_ReturnsTheItem()
    {
        using var json = await GetCatalogItemAsync("Name", CatalogReader());

        json.RootElement.GetProperty("attributes").GetProperty("OBJECTID").GetInt64().Should().Be(100);
    }

    private async Task<JsonDocument> GetCatalogItemAsync(string maskedField, IImageServerCatalogReader reader)
    {
        var context = CreateContext(maskedField);
        var handler = new ImageServerCatalogQueryHandler(
            _graphProvider,
            reader,
            context.RequestServices.GetRequiredService<IFieldMaskSource>(),
            NullLogger<ImageServerCatalogQueryHandler>.Instance);

        return JsonDocument.Parse(await ExecuteAsync(
            context, await handler.GetCatalogItemAsync(context, 1, 100, CancellationToken.None)));
    }

    private async Task<JsonDocument> QueryCatalogAsync(string maskedField, (string Name, string Value) parameter)
    {
        var context = CreateContext(maskedField);
        var handler = new ImageServerCatalogQueryHandler(
            _graphProvider,
            CatalogReader(),
            context.RequestServices.GetRequiredService<IFieldMaskSource>(),
            NullLogger<ImageServerCatalogQueryHandler>.Instance);

        var body = await ExecuteAsync(
            context, await handler.QueryCatalogAsync(context, 1, Values(parameter), CancellationToken.None));

        return JsonDocument.Parse(body);
    }

    [UnitTheory]
    [InlineData("OBJECTID", null)]
    [InlineData("Name", 100L)]
    [Operation(Operations.Query)]
    public async Task Find_ImageId_IsNullWhenTheObjectIdIsMasked(string maskedField, long? expected)
    {
        var handler = new ImageServerFindHandler(_graphProvider, CatalogReader(), NullLogger<ImageServerFindHandler>.Instance);
        var context = CreateContext(maskedField);

        var body = await ExecuteAsync(
            context,
            await handler.FindAsync(
                context, 1, Values(("toGeometry", """{"x":0,"y":0,"spatialReference":{"wkid":4326}}""")), CancellationToken.None));

        using var json = JsonDocument.Parse(body);
        var image = json.RootElement.GetProperty("images")[0];
        long? id = image.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;
        id.Should().Be(expected);
    }

    private static Dictionary<string, StringValues> Values((string Name, string Value) parameter)
        => new(StringComparer.OrdinalIgnoreCase) { [parameter.Name] = parameter.Value };

    private static ImageServerCatalogTimeFields ResolveCatalogTime(string startField, string maskedField)
    {
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { AcquisitionDate = AcquiredOn };
        return ImageServerCatalogTime.Resolve((startField, null, null), [raster], [maskedField])!;
    }

    private static IImageServerCatalogReader CatalogReader()
    {
        var reader = Substitute.For<IImageServerCatalogReader>();
        reader.ReadAsync(Arg.Any<int>(), Arg.Any<ImageServerCatalogQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ImageServerCatalogPage
            {
                Items = [new ImageServerCatalogItem { ObjectId = 100, Name = "scene", PixelType = "8BUI" }],
                TotalCount = 1,
                ExceededTransferLimit = false,
                AggregateExtent = null,
            });
        return reader;
    }

    private Task<IResult> ServiceInfoAsync(HttpContext context)
        => new ImageServerMetadataHandler(
            _graphProvider,
            _rasterStore,
            Substitute.For<IImageServerMultidimensionalInfoBuilder>(),
            NullLogger<ImageServerMetadataHandler>.Instance).GetServiceInfoAsync(context, 1);

    private async Task<string> ExecuteWmtsAsync(DefaultHttpContext context, string query)
    {
        context.Request.QueryString = new QueryString(query);
        var tileHandler = new ImageServerTileHandler(
            _graphProvider, _rasterStore, NullLogger<ImageServerTileHandler>.Instance, Substitute.For<ICogTileResolver>());
        var handler = new ImageServerWmtsHandler(
            tileHandler,
            _graphProvider,
            _rasterStore,
            Substitute.For<ITileMatrixSetRegistry>(),
            Options.Create(new ImageServerTileMatrixSetOptions()));
        return await ExecuteAsync(context, await handler.HandleAsync(context, 1, "1", cancellationToken: CancellationToken.None));
    }

    private static async Task<string> ExecuteAsync(DefaultHttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        return Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
    }

    private DefaultHttpContext CreateContext(string maskedField)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns(ImmutableArray.Create(maskedField));
        return CreateContext(masks);
    }

    private DefaultHttpContext CreateContext(IFieldMaskSource masks)
    {
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement(Arg.Any<string>()).Returns(call => new LicenseEntitlementDecision(
            call.Arg<string>(), true, default, default, RequiredEdition: null, UpgradeMessage: string.Empty));
        var transform = Substitute.For<ICoordinateTransformService>();
        return ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer", services =>
        {
            services.AddSingleton(masks);
            services.AddSingleton(licensing);
            services.AddSingleton(transform);
            services.AddSingleton(_rasterStore);
            services.AddOptions();
        });
    }
}
