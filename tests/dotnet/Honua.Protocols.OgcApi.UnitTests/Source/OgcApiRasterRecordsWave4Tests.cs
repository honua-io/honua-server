// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Coverages.Handlers;
using Honua.Protocols.Ogc.Api.Records;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OgcApiRasterRecordsWave4Tests
{
    private static readonly MetadataV2TimeRange SecretSpan = new()
    {
        Start = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
        End = new DateTimeOffset(2024, 12, 31, 0, 0, 0, TimeSpan.Zero)
    };

    [UnitTest]
    public async Task TryAcquireCoverageRenderLeaseAsync_HighBandCount_RejectsWithMaxBands()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions());
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IRasterAdmissionPolicy>(policy)
            .BuildServiceProvider();
        var context = CreateContext(services, "/ogc/coverages/collections/1/coverage");

        var (lease, error) = await OgcCoveragesHandler.TryAcquireCoverageRenderLeaseAsync(
            context,
            (64, 64, RasterAdmissionOptions.DefaultMaxBands + 1, 2),
            CancellationToken.None);

        lease.Should().BeNull();
        error.Should().NotBeNull();
        await error!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("dimension").GetString().Should().Be("maxBands");
    }

    [UnitTest]
    public async Task TryAcquireCoverageRenderLeaseAsync_Float64MultiBand_AccountsForSampleWidth()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions());
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IRasterAdmissionPolicy>(policy)
            .BuildServiceProvider();
        var context = CreateContext(services, "/ogc/coverages/collections/1/coverage");

        // 2048 * 2048 * 5 bands * 8 bytes (64BF) = 160 MiB > 128 MiB DefaultMaxDecodedBytes.
        var (lease, error) = await OgcCoveragesHandler.TryAcquireCoverageRenderLeaseAsync(
            context,
            (2048, 2048, 5, 8),
            CancellationToken.None);

        lease.Should().BeNull();
        error.Should().NotBeNull();
        await error!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("dimension").GetString().Should().Be("maxDecodedBytes");
    }

    [UnitTest]
    public async Task Records_MaskedTemporalField_HidesTemporalExtentAndBlocksDatetimeFiltering()
    {
        using var maskedServices = CreateRecordsServices(maskedFields: ["observed_at"]);
        using var itemsDoc = await SearchRecordsAsync(maskedServices, datetime: null);
        var features = itemsDoc.RootElement.GetProperty("features").EnumerateArray().ToArray();

        var datasetRecord = features.Single(f => f.GetProperty("id").GetString() == "layer:timed-pub");
        datasetRecord.GetProperty("time").ValueKind.Should().Be(JsonValueKind.Null);

        var serviceRecord = features.Single(f => f.GetProperty("id").GetString() == "service:timed-svc");
        serviceRecord.GetProperty("time").ValueKind.Should().Be(JsonValueKind.Null);

        using var itemResponse = await GetRecordItemAsync(maskedServices, "layer:timed-pub");
        itemResponse.Status.Should().Be(StatusCodes.Status200OK);
        itemResponse.Body.RootElement.GetProperty("time").ValueKind.Should().Be(JsonValueKind.Null);

        // A record whose temporal extent is hidden has no known time span, so datetime filters
        // inside and outside the true 2024 span must return identical sets (no probing oracle).
        using var insideDoc = await SearchRecordsAsync(
            maskedServices,
            datetime: "2024-06-01T00:00:00Z/2024-07-01T00:00:00Z");
        using var outsideDoc = await SearchRecordsAsync(
            maskedServices,
            datetime: "1999-01-01T00:00:00Z/1999-12-31T00:00:00Z");
        var insideIds = insideDoc.RootElement.GetProperty("features").EnumerateArray()
            .Select(static f => f.GetProperty("id").GetString()).ToArray();
        var outsideIds = outsideDoc.RootElement.GetProperty("features").EnumerateArray()
            .Select(static f => f.GetProperty("id").GetString()).ToArray();
        insideIds.Should().Equal(outsideIds);
    }

    [UnitTest]
    public async Task Records_UnmaskedTemporalField_RetainsTemporalExtentAndDatetimeFiltering()
    {
        using var unmaskedServices = CreateRecordsServices(maskedFields: []);
        using var itemsDoc = await SearchRecordsAsync(
            unmaskedServices,
            datetime: "2024-06-01T00:00:00Z/2024-07-01T00:00:00Z");
        var features = itemsDoc.RootElement.GetProperty("features").EnumerateArray().ToArray();

        var datasetRecord = features.Single(f => f.GetProperty("id").GetString() == "layer:timed-pub");
        datasetRecord.GetProperty("time").GetProperty("interval").EnumerateArray()
            .Select(static bound => bound.GetString())
            .Should().Equal("2024-01-01T00:00:00Z", "2024-12-31T00:00:00Z");

        var serviceRecord = features.Single(f => f.GetProperty("id").GetString() == "service:timed-svc");
        serviceRecord.GetProperty("time").GetProperty("interval").EnumerateArray()
            .Select(static bound => bound.GetString())
            .Should().Equal("2024-01-01T00:00:00Z", "2024-12-31T00:00:00Z");

        using var outsideDoc = await SearchRecordsAsync(
            unmaskedServices,
            datetime: "1999-01-01T00:00:00Z/1999-12-31T00:00:00Z");
        outsideDoc.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);
    }

    private static ServiceProvider CreateRecordsServices(ImmutableArray<string> maskedFields)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("timed-resource", "timed-dataset", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("timed-binding", "timed-resource", "timed", storageLayerId: 1)
            .AddService("timed-svc", "timed-svc", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("timed-pub", "timed-svc", "timed-resource", layerIndex: 0, storageBindingId: "timed-binding", isPrimary: true)
            .Build();

        graph = graph with
        {
            Resources = graph.Resources.Select(resource => resource with
            {
                SchemaFields =
                [
                    new MetadataV2Field
                    {
                        Name = "observed_at",
                        Type = MetadataV2FieldType.DateTime,
                        Hidden = false
                    }
                ],
                Temporal = new MetadataV2ObjectTemporal
                {
                    StartTimeField = "observed_at",
                    Extent = SecretSpan
                }
            }).ToArray()
        };

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(maskedFields);

        return new ServiceCollection()
            .AddLogging()
            .AddValidationServices()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph))
            .AddSingleton(maskSource)
            .BuildServiceProvider();
    }

    private static async Task<JsonDocument> SearchRecordsAsync(ServiceProvider services, string? datetime)
    {
        var context = CreateContext(services, "/ogc/records/collections/honua-catalog/items");
        var provider = services.GetRequiredService<IMetadataV2GraphProvider>();
        var method = typeof(OgcRecordsEndpoints).GetMethod("HandleGetItems", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = await (Task<IResult>)method.Invoke(
            null,
            ["honua-catalog", context, null, null, datetime, 100, null, null, null, null, null, provider])!;
        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    private static async Task<ItemResponse> GetRecordItemAsync(ServiceProvider services, string id)
    {
        var context = CreateContext(services, $"/ogc/records/collections/honua-catalog/items/{id}");
        var provider = services.GetRequiredService<IMetadataV2GraphProvider>();
        var method = typeof(OgcRecordsEndpoints).GetMethod("HandleGetItem", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = await (Task<IResult>)method.Invoke(null, ["honua-catalog", id, context, null, provider])!;
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return new ItemResponse(context.Response.StatusCode, await JsonDocument.ParseAsync(context.Response.Body));
    }

    private static DefaultHttpContext CreateContext(ServiceProvider services, string path)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("honua.example");
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed record ItemResponse(int Status, JsonDocument Body) : IDisposable
    {
        public void Dispose() => Body.Dispose();
    }
}
