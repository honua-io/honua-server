// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Edr;

internal static class EdrTestHarness
{
    internal const int SharedStorageId = 42;
    internal const long RasterId = 9001;

    internal static (IServiceProvider Services, EdrHandler Handler) CreateHandler()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetPrimaryRasterInfoAsync(SharedStorageId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(new RasterInfo
            {
                Id = RasterId,
                LayerId = SharedStorageId,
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
            .AddStorageBinding("west-binding", "west", "west", storageLayerId: SharedStorageId)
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

    internal static DefaultHttpContext Context(IServiceProvider services, string path, string query = "")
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

    internal static DefaultHttpContext ContextWithAccept(DefaultHttpContext context, string accept)
    {
        context.Request.Headers.Accept = accept;
        return context;
    }

    internal static async Task<int> StatusAsync(IServiceProvider services, IResult result)
    {
        var context = Context(services, "/");
        await result.ExecuteAsync(context);
        return context.Response.StatusCode;
    }

    internal static async Task<JsonDocument> ExecuteAsync(IServiceProvider services, IResult result)
    {
        var context = Context(services, "/");
        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }
}
