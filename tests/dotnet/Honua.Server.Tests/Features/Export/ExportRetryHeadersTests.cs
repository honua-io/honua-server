// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Io.Export;
using Honua.Plugins.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Export;

public sealed class ExportRetryHeadersTests
{
    [UnitTest]
    public async Task HandleExport_WhenQueueIsFull_Returns503WithHonuaRetryableAndRetryAfterHeaders()
    {
        await using var services = CreateQueueFullServices();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();

        var result = await InvokeHandleExportAsync(new ExportInvocation
        {
            Context = context,
            ResourceValidator = CreateValidLayerValidator(),
            FeatureReader = CreateLargeCountReader()
        });
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        context.Response.Headers.RetryAfter.ToString().Should().Be("5");
    }

    private static ServiceProvider CreateQueueFullServices()
    {
        var exportJobService = Substitute.For<IExportJobService>();
        exportJobService.StartAsync(Arg.Any<ExportJob>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException(ExportJobService.QueueFullMessage));

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(exportJobService)
            .AddSingleton(Substitute.For<ICloudFileStorage>())
            .AddSingleton(Options.Create(new RbacOptions()))
            .BuildServiceProvider();
    }

    private static IResourceValidator CreateValidLayerValidator()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Name = "parcels" },
            SchemaFields = [],
        };
        var triple = new MetadataV2ServiceLayerTriple(
            new MetadataV2Service(),
            new MetadataV2Layer(),
            resource)
        {
            StorageLayerId = 1,
        };
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple));
        return validator;
    }

    private static IFeatureReader CreateLargeCountReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(60_000L);
        return reader;
    }

    [UnitTest]
    public async Task HandleExport_WhenFormatIsMissing_Returns400WithValidFormats()
    {
        var method = typeof(ExportEndpoints).GetMethod(
            "HandleExport",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var formatParameter = method.GetParameters().Single(parameter => parameter.Name == "format");
        new NullabilityInfoContext().Create(formatParameter).ReadState.Should().Be(NullabilityState.Nullable);

        await using var services = CreateQueueFullServices();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();

        var result = await InvokeHandleExportAsync(new ExportInvocation
        {
            Context = context,
            ResourceValidator = CreateValidLayerValidator(),
            FeatureReader = CreateLargeCountReader(),
            Format = null
        });
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        document.RootElement.GetProperty("detail").GetString().Should()
            .Be("Invalid export format ''. Valid formats: csv, geojson, shapefile, gpkg, geoparquet, geoparquet-1.1");
    }

    private sealed class ExportInvocation
    {
        public required HttpContext Context { get; init; }
        public required IResourceValidator ResourceValidator { get; init; }
        public required IFeatureReader FeatureReader { get; init; }
        public string? Format { get; init; } = "csv";
    }

    private static Task<IResult> InvokeHandleExportAsync(ExportInvocation invocation)
    {
        var method = typeof(ExportEndpoints).GetMethod(
            "HandleExport",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        return (Task<IResult>)method.Invoke(
            null,
            [
                "test", 0, invocation.Format, null, null, null, null,
                invocation.ResourceValidator,
                invocation.FeatureReader,
                Substitute.For<IStreamingFeatureStore>(),
                Substitute.For<ICrsRegistry>(),
                Substitute.For<IFeatureOutputFormatRegistry>(),
                invocation.Context,
                CancellationToken.None,
            ])!;
    }
}
