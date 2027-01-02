// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.FileStorage;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Server.Features.Protocols.Cog;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols;

public sealed class S3TransientAvailabilityTests
{
    public static TheoryData<Exception> TransientS3Failures =>
    [
        new AmazonS3Exception("slow down") { StatusCode = HttpStatusCode.ServiceUnavailable, ErrorCode = "SlowDown" },
        new TaskCanceledException("s3 sdk timeout"),
    ];

    [UnitTheory]
    [MemberData(nameof(TransientS3Failures))]
    public async Task CogTileEndpoint_WhenS3IsTransientlyUnavailable_Returns503WithRetryHeaders(Exception failure)
    {
        using var client = new FaultingS3Client(failure);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var endpoint = CreateCogEndpoint(new AwsS3RangeReader(client), cache);
        var context = CreateHttpContext("/api/v1/cloud-rasters/7/tiles/WebMercatorQuad/0/0/0.png");

        var result = await endpoint.HandleTileAsync(new CogTileRouteInput
        {
            Context = context,
            Id = 7,
            TileMatrixSetId = "WebMercatorQuad",
            Z = 0,
            X = 0,
            Y = 0,
            Format = "png",
        }, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        int.Parse(context.Response.Headers["Retry-After"].ToString(), CultureInfo.InvariantCulture).Should().BeGreaterThan(0);
    }

    private static CogTileEndpointService CreateCogEndpoint(ICloudRangeReader reader, IMemoryCache cache)
    {
        var registration = new CogRegistration
        {
            Id = 7,
            LayerId = 1,
            Name = "transient-cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            ObjectKey = "cog.tif",
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var store = Substitute.For<ICogStore>();
        store.GetAsync(registration.Id, Arg.Any<CancellationToken>()).Returns(registration);
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var resolver = new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [reader],
            MetadataReader = new CogMetadataExtractor(),
            CogStore = store,
            Cache = cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            TileMatrixSets = registry,
        });
        var (graph, authorizer) = CreateAuthorizedCogGraph();
        return new CogTileEndpointService(new CogTileEndpointDependencies
        {
            Store = store,
            Resolver = resolver,
            GraphProvider = graph,
            LayerAccessAuthorizer = authorizer,
            ProblemWriter = new CogUnsupportedProblemWriter(
                new NativeGeoprocessingWorkers(new RuntimeProfileAvailability(Substitute.For<IExecutionJobDefinitionRegistry>()))),
            TileMatrixSets = registry,
        });
    }

    [UnitTheory]
    [MemberData(nameof(TransientS3Failures))]
    public async Task PMTilesProxyService_WhenS3IsTransientlyUnavailable_ThrowsServiceUnavailable(Exception failure)
    {
        using var client = new FaultingS3Client(failure);
        var options = Options.Create(new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = new AwsS3Options { BucketName = "bucket", Region = "us-east-1" },
        });
        var storage = new AwsS3FileStorage(
            options,
            NullLogger<AwsS3FileStorage>.Instance,
            Substitute.For<IUploadProgressStore>(),
            client);
        var service = new PMTilesProxyService(storage, [new AwsS3RangeReader(client)], [new AwsS3NotFoundClassifier()], options);

        var act = () => service.ResolveAsync("pmtiles/demo.pmtiles", CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<ServiceUnavailableException>();
        thrown.Which.RetryAfterSeconds.Should().BeGreaterThan(0);

        var context = CreateHttpContext("/api/v1/tiles/pmtiles/pmtiles/demo.pmtiles");
        var result = await PMTilesProxyEndpoints.HandleProxy(
            "pmtiles/demo.pmtiles",
            context,
            service,
            Substitute.For<IMetadataV2GraphProvider>(),
            NullLoggerFactory.Instance,
            CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        int.Parse(context.Response.Headers["Retry-After"].ToString(), CultureInfo.InvariantCulture).Should().BeGreaterThan(0);
    }

    [UnitTest]
    public async Task AttachmentHandler_WhenStorageThrowsServiceUnavailable_Returns503WithRetryHeaders()
    {
        var store = Substitute.For<IAttachmentStore>();
        var unavailable = new ServiceUnavailableException("Object storage is temporarily unavailable.", retryAfterSeconds: 5);
        store.ListAsync(1, 10, Arg.Any<CancellationToken>()).Returns([]);
        store.GetAsync(1, 10, 4, Arg.Any<CancellationToken>())
            .Returns(Attachment.Create(4, 10, 1, "old.txt", "text/plain", 3, DateTime.UtcNow, "old-key"));
        store.UploadAsync(1, 10, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Attachment>(unavailable));
        store.ReplaceAsync(1, 10, 4, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Attachment>(unavailable));
        store.DownloadAsync(1, 10, 4, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AttachmentContent?>(unavailable));

        var limits = new AttachmentLimits();
        var security = new FileUploadSecurityOptions();
        var logger = NullLogger<AttachmentOperations>.Instance;

        await AssertAttachment503Async(
            "/rest/services/default/FeatureServer/1/10/addAttachment",
            ctx => AttachmentHandler.AddAttachmentAsync(ctx, 1, 10, CreateTextFile(), null, store, limits, security, logger, CancellationToken.None));
        await AssertAttachment503Async(
            "/rest/services/default/FeatureServer/1/10/updateAttachment",
            ctx => AttachmentHandler.UpdateAttachmentAsync(ctx, 1, 10, 4, CreateTextFile(), null, store, limits, security, logger, CancellationToken.None));
        await AssertAttachment503Async(
            "/rest/services/default/FeatureServer/1/10/attachments/4",
            ctx => AttachmentHandler.DownloadAttachmentAsync(ctx, 1, 10, 4, store, logger, CancellationToken.None));
    }

    [UnitTest]
    public async Task AddAttachment_WhenTheDatabaseConnectionDropsDuringTheWrite_IsNotReportedAsRetryable()
    {
        var store = Substitute.For<IAttachmentStore>();
        store.ListAsync(1, 10, Arg.Any<CancellationToken>()).Returns([]);
        store.UploadAsync(1, 10, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Attachment>(new NpgsqlException("connection lost", new IOException("reset by peer"))));
        var context = CreateHttpContext("/rest/services/default/FeatureServer/1/10/addAttachment");

        var result = await AttachmentHandler.AddAttachmentAsync(
            context, 1, 10, CreateTextFile(), null, store, new AttachmentLimits(), new FileUploadSecurityOptions(),
            NullLogger<AttachmentOperations>.Instance, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.Headers.ContainsKey("Honua-Retryable").Should().BeFalse();
        context.Response.Headers.ContainsKey("Retry-After").Should().BeFalse();
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status500InternalServerError);
    }

    [UnitTheory]
    [MemberData(nameof(TransientS3Failures))]
    public async Task UploadAsync_WhenS3IsTransientlyUnavailable_RecordsTheUploadAsFailed(Exception failure)
    {
        using var client = new FaultingS3Client(failure);
        var progress = new InMemoryUploadProgressStore();
        var storage = new AwsS3FileStorage(
            Options.Create(new CloudStorageOptions
            {
                Provider = CloudStorageProvider.AwsS3,
                AwsS3 = new AwsS3Options { BucketName = "bucket", Region = "us-east-1" },
            }),
            NullLogger<AwsS3FileStorage>.Instance,
            progress,
            client);
        await using var content = new MemoryStream("payload"u8.ToArray());

        var act = () => storage.UploadAsync(new FileUploadRequest
        {
            Content = content,
            FileName = "data.geojson",
            ContentType = "application/geo+json",
            UploadId = "transient-upload",
        });

        await act.Should().ThrowAsync<ServiceUnavailableException>();
        (await progress.GetProgressAsync("transient-upload"))!.Status.Should().Be(OperationStatus.Failed);
    }

    private static async Task AssertAttachment503Async(string path, Func<HttpContext, Task<IResult>> invoke)
    {
        var context = CreateHttpContext(path);
        var result = await invoke(context);
        await result.ExecuteAsync(context);

        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        context.Response.Headers["Retry-After"].ToString().Should().Be("5");
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    private static FormFile CreateTextFile()
    {
        var bytes = Encoding.UTF8.GetBytes("hello");
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "attachment", "note.txt")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/plain",
        };
    }

    private static DefaultHttpContext CreateHttpContext(string path)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            TraceIdentifier = "trace-s3-transient-test",
            Response = { Body = new MemoryStream() },
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        return context;
    }

    private static (IMetadataV2GraphProvider Graph, ILayerAccessAuthorizer Authorizer) CreateAuthorizedCogGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-cog-1", "cog-raster", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("bind-cog-1", "res-cog-1", "rasters:1", storageLayerId: 1)
            .AddService("svc-cog-1", "cog-service", protocols: [ServiceProtocols.ImageServer])
            .AddPublication("pub-cog-1", "svc-cog-1", "res-cog-1", layerIndex: 1, storageBindingId: "bind-cog-1")
            .BuildProvider();

        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<MetadataV2Layer>(), Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(), Arg.Any<AuthorizationOperation>(), Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());

        return (graph, authorizer);
    }

    private sealed class FaultingS3Client(Exception failure)
        : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
            => Task.FromException<GetObjectMetadataResponse>(failure);

        public override Task<GetObjectResponse> GetObjectAsync(
            GetObjectRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromException<GetObjectResponse>(failure);

        public override Task<PutObjectResponse> PutObjectAsync(
            PutObjectRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromException<PutObjectResponse>(failure);
    }
}
