// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Protocols.Ogc.Api.Edr;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Edr;

public sealed class EdrCoverageJsonSchemaTests
{
    private const int StorageLayerId = 42;
    private const long RasterId = 9001;

    [UnitTest]
    public async Task CollectionPositionAndCube_ParameterLabelsAndDescriptions_UseI18nObjects()
    {
        var (services, handler) = CreateHarness();

        using var collection = await ExecuteAsync(
            services,
            await handler.GetCollectionAsync(Context(services, "/edr/collections/42", ""), "42", CancellationToken.None));
        AssertLocalizedParameter(collection.RootElement.GetProperty("parameter_names").GetProperty("band_1"));

        using var position = await ExecuteAsync(
            services,
            await handler.GetPositionAsync(Context(services, "/edr/collections/42/position", "?coords=POINT(1%202)"), "42", CancellationToken.None));
        AssertLocalizedParameter(position.RootElement.GetProperty("parameters").GetProperty("band_1"));
        AssertTemporalCalendar(position.RootElement.GetProperty("domain").GetProperty("referencing"));

        using var cube = await ExecuteAsync(
            services,
            await handler.GetCubeAsync(Context(services, "/edr/collections/42/cube", "?bbox=0,0,2,2&resolution-x=1"), "42", CancellationToken.None));
        AssertLocalizedParameter(cube.RootElement.GetProperty("parameters").GetProperty("band_1"));
        AssertTemporalCalendar(cube.RootElement.GetProperty("domain").GetProperty("referencing"));
    }

    [UnitTest]
    public void EdrUnitLabel_SerializedAsCoverageJson_UsesI18nObject()
    {
        var parameter = new EdrParameter
        {
            Description = ImmutableDictionary.CreateRange([KeyValuePair.Create("en", "Elevation")]),
            Unit = new EdrUnit
            {
                Label = ImmutableDictionary.CreateRange([KeyValuePair.Create("en", "metres")]),
                Symbol = "m",
            },
            ObservedProperty = new EdrObservedProperty
            {
                Label = ImmutableDictionary.CreateRange([KeyValuePair.Create("en", "height")]),
            },
        };
        var coverage = new CoverageJson
        {
            Domain = new CoverageJsonDomain
            {
                DomainType = "PointSeries",
                Axes = ImmutableDictionary<string, CoverageJsonAxis>.Empty,
                Referencing = [],
            },
            Parameters = ImmutableDictionary.CreateRange([KeyValuePair.Create("height", parameter)]),
            Ranges = ImmutableDictionary<string, CoverageJsonRange>.Empty,
        };

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(coverage, EdrJsonContext.Default.CoverageJson));
        var unitLabel = doc.RootElement.GetProperty("parameters").GetProperty("height")
            .GetProperty("unit").GetProperty("label");
        unitLabel.ValueKind.Should().Be(JsonValueKind.Object);
        unitLabel.GetProperty("en").GetString().Should().Be("metres");
    }

    private static void AssertLocalizedParameter(JsonElement parameter)
    {
        var description = parameter.GetProperty("description");
        description.ValueKind.Should().Be(JsonValueKind.Object);
        description.GetProperty("en").GetString().Should().Be("Coverage band 1");

        var label = parameter.GetProperty("observedProperty").GetProperty("label");
        label.ValueKind.Should().Be(JsonValueKind.Object);
        label.GetProperty("en").GetString().Should().Be("band_1");
    }

    private static void AssertTemporalCalendar(JsonElement referencing)
    {
        var temporal = referencing.EnumerateArray()
            .Single(item => item.GetProperty("system").GetProperty("type").GetString() == "TemporalRS");
        temporal.GetProperty("system").GetProperty("calendar").GetString().Should().Be("Gregorian");
    }

    private static (ServiceProvider Services, EdrHandler Handler) CreateHarness()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetPrimaryRasterInfoAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(new RasterInfo
            {
                Id = RasterId,
                LayerId = StorageLayerId,
                Name = "shared",
                Width = 8,
                Height = 8,
                BandCount = 1,
                PixelType = "F32",
            }));
        rasterStore.IdentifyAsync(
                Arg.Any<int>(),
                Arg.Any<long>(),
                Arg.Any<double>(),
                Arg.Any<double>(),
                Arg.Any<int?>(),
                Arg.Any<RasterIdentifyRendering?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new PixelValueResult
            {
                X = call.ArgAt<double>(2),
                Y = call.ArgAt<double>(3),
                HasData = true,
                BandValues = new Dictionary<int, object?> { [1] = 3d },
            }));

        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc", "coverages", protocols: [ServiceProtocols.OgcApiCoverages])
            .AddResource("west", "west-dem", MetadataV2ObjectType.RasterDataset, accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("west-binding", "west", "west", storageLayerId: StorageLayerId)
            .AddPublication(
                "pub-west",
                "svc",
                "west",
                storageBindingId: "west-binding",
                serviceLocalId: "west-dem",
                isPrimary: true,
                publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();
        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graph)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddLogging()
            .BuildServiceProvider();
        var handler = new EdrHandler(new EdrDependencies(
            graph,
            rasterStore,
            Substitute.For<ICoordinateTransformService>()));
        return (services, handler);
    }

    private static DefaultHttpContext Context(IServiceProvider services, string path, string query)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path;
        if (query.Length > 0)
        {
            context.Request.QueryString = new QueryString(query);
        }

        context.Response.Body = new MemoryStream();
        context.User = new ClaimsPrincipal(new ClaimsIdentity());
        return context;
    }

    private static async Task<JsonDocument> ExecuteAsync(IServiceProvider services, IResult result)
    {
        var context = Context(services, "/", "");
        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }
}
