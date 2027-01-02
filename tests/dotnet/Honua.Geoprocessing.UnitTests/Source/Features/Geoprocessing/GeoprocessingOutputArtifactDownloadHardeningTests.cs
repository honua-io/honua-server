// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Geoprocessing;

[Trait("Tier", "Fast")]
public sealed class GeoprocessingOutputArtifactDownloadHardeningTests
{
    [Theory]
    [InlineData("image/tiff", "image/tiff")]
    [InlineData("image/png", "image/png")]
    [InlineData("application/geo+json", "application/geo+json")]
    [InlineData("application/x-netcdf", "application/x-netcdf")]
    [InlineData("application/octet-stream", "application/octet-stream")]
    [InlineData("text/html", "application/octet-stream")]
    [InlineData("image/svg+xml", "application/octet-stream")]
    [InlineData("application/xhtml+xml", "application/octet-stream")]
    [InlineData("application/javascript", "application/octet-stream")]
    [InlineData("text/javascript", "application/octet-stream")]
    [InlineData("application/xml", "application/octet-stream")]
    [InlineData("text/html; charset=utf-8", "application/octet-stream")]
    [InlineData(null, "application/octet-stream")]
    public void ResolveSafeDownloadMediaType_EnforcesAllowlist(string? declared, string expected)
        => RasterDescriptorChecks.ResolveSafeDownloadMediaType(declared).Should().Be(expected);

    [UnitTest]
    public async Task DownloadEndpoint_ActiveMediaType_SetsHardenedHeadersAndFallsBackToOctetStream()
    {
        var payload = Encoding.UTF8.GetBytes("<script>alert(1)</script>");
        var descriptor = BuildDescriptor("job-1", "text/html", payload);
        using var storedStream = new MemoryStream(payload);
        var context = await ExecuteDownloadAsync(descriptor, storedStream);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().Be("application/octet-stream");
        context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        context.Response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
        context.Response.Headers.ContentDisposition.ToString().Should().Be("attachment");
        ((MemoryStream)context.Response.Body).ToArray().Should().Equal(payload);
    }

    [UnitTest]
    public async Task DownloadEndpoint_TamperedStagedContent_FailsChecksumAndDoesNotStreamCorruptedBytes()
    {
        var original = Encoding.UTF8.GetBytes("valid-raster-bytes");
        var tampered = Encoding.UTF8.GetBytes("corrupted-payload!");
        var descriptor = BuildDescriptor("job-2", "image/tiff", original);
        using var storedStream = new MemoryStream(tampered);
        var context = await ExecuteDownloadAsync(descriptor, storedStream);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().NotContain("corrupted-payload!");
        body.Should().Contain("checksum");
    }

    [UnitTest]
    public async Task DownloadEndpoint_NonSeekableStreamWithValidChecksum_VerifiesAndStreamsPayload()
    {
        var payload = Encoding.UTF8.GetBytes("non-seekable-geotiff-bytes");
        var descriptor = BuildDescriptor("job-3", "image/tiff", payload);
        using var storedStream = new NonSeekableReadStream(payload);
        var context = await ExecuteDownloadAsync(descriptor, storedStream);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.ContentType.Should().Be("image/tiff");
        context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        context.Response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
        context.Response.Headers.ContentDisposition.ToString().Should().Be("attachment");
        ((MemoryStream)context.Response.Body).ToArray().Should().Equal(payload);
    }

    [UnitTest]
    public async Task DownloadEndpoint_SeekableStreamThrowsDuringChecksum_DisposesStream()
    {
        var payload = Encoding.UTF8.GetBytes("seekable-payload");
        var descriptor = BuildDescriptor("job-4", "image/tiff", payload);
        await using var failingStream = new FailingSeekableMemoryStream(payload);

        var act = async () => await ExecuteDownloadAsync(descriptor, failingStream);

        await act.Should().ThrowAsync<OperationCanceledException>();
        failingStream.WasDisposed.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("invalid-data", StatusCodes.Status500InternalServerError)]
    [InlineData("invalid-operation", StatusCodes.Status500InternalServerError)]
    [InlineData("unavailable", StatusCodes.Status404NotFound)]
    [InlineData("unauthorized", StatusCodes.Status404NotFound)]
    public async Task DownloadEndpoint_FeatureStreamSpoolFailure_LogsWarningAndReturnsExpectedStatus(
        string failureKind,
        int expectedStatusCode)
    {
        var jobId = $"job-stream-{failureKind}";
        Exception failure = failureKind switch
        {
            "invalid-data" => new InvalidDataException("digest mismatch sentinel"),
            "invalid-operation" => new InvalidOperationException("corrupt row sentinel"),
            "unavailable" => new FeatureStreamUnavailableException("reworded missing object sentinel"),
            _ => new FeatureStreamAuthorizationException("workspace expired sentinel"),
        };

        var entries = new List<(LogLevel Level, string Message, Exception? Exception)>();
        var context = await ExecuteFailingStreamDownloadAsync(jobId, failure, entries);

        context.Response.StatusCode.Should().Be(expectedStatusCode);
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().NotContain("sentinel");
        body.Should().NotContain(expectedStatusCode == StatusCodes.Status404NotFound ? "integrity" : "not available");
        entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && ReferenceEquals(entry.Exception, failure)
            && entry.Message.Contains(jobId, StringComparison.Ordinal)
            && entry.Message.Contains("artifact 0 ", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task DurableFeatureStream_SizeMismatch_ThrowsIntegrityExceptionNotUnavailable()
    {
        const string jobId = "job-size-mismatch";
        var options = new GeoprocessingOutputStagingOptions { Enabled = true, StoreReference = "gp-outputs", KeyPrefix = "gp/outputs" };
        var objectKey = GeoprocessingOutputObjectKeys.Build(options.KeyPrefix, jobId, 1, "features", "features.ndjson");
        var streamRef = new DurableFeatureStream
        {
            JobId = jobId,
            Attempt = 1,
            ObjectKey = objectKey,
            StoreReference = options.StoreReference,
            Provider = CloudStorageProvider.Local,
            Count = 1,
            Bytes = 32,
            Sha256 = new string('a', 64),
        }.Serialize();
        var job = CreateOwnedStreamJob(jobId, streamRef);
        var jobs = Substitute.For<IExecutionJobStore>();
        jobs.GetAsync(jobId, Arg.Any<CancellationToken>()).Returns(job);
        var store = Substitute.For<IGeoprocessingOutputObjectStore>();
        store.Provider.Returns(CloudStorageProvider.Local);
        store.StoreReference.Returns(options.StoreReference);
        store.GetInfoAsync(objectKey, Arg.Any<CancellationToken>())
            .Returns(new GeoprocessingStagedObjectInfo(objectKey, 33, DateTimeOffset.UtcNow));

        var act = async () =>
        {
            await foreach (var _ in DurableFeatureStream.ReadAsync(streamRef, job, jobs, store, options))
            {
            }
        };

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().NotBeOfType<FeatureStreamUnavailableException>();
        thrown.Which.Should().NotBeOfType<FeatureStreamAuthorizationException>();
        thrown.Which.Message.Should().Contain("size");
    }

    private static ExecutionJobRecord CreateOwnedStreamJob(string jobId, string streamRef) => new()
    {
        OperationId = jobId,
        Status = ExecutionJobStatus.Succeeded,
        AttemptCount = 1,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        ArtifactReferences = [streamRef],
        Audit = new OperationAuditInfo
        {
            RequestedBy = "actor-1",
            SubmitterSecurityContext = new JobSecurityContext("actor-1", "tenant-1", []) { OwnerActorId = "actor-1" },
        },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.LocalProcess,
            Backend = "local",
            WorkloadName = "geometry.buffer",
        },
    };

    private static async Task<DefaultHttpContext> ExecuteFailingStreamDownloadAsync(
        string jobId,
        Exception failure,
        List<(LogLevel Level, string Message, Exception? Exception)> entries)
    {
        var streamRef = BuildFeatureStreamRef(jobId);
        var reader = Substitute.For<IGeoprocessingFeatureStreamReader>();
        reader.ReadRowsAsync(streamRef, Arg.Any<ExecutionJobRecord>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => ThrowingRows(failure));

        var jobService = CreateStreamJobService(jobId, streamRef);
        var outputStore = Substitute.For<IGeoprocessingOutputObjectStore>();
        outputStore.Provider.Returns(CloudStorageProvider.Local);
        outputStore.StoreReference.Returns("gp-outputs");

        var loggerProvider = CreateRecordingLoggerProvider(entries);
        await using var app = BuildDownloadApp(jobService, outputStore, services =>
        {
            services.AddLogging(logging => logging.AddProvider(loggerProvider));
            services.AddSingleton(reader);
        });
        return await InvokeContentEndpointAsync(app, jobId);
    }

    private static string BuildFeatureStreamRef(string jobId) => new DurableFeatureStream
    {
        JobId = jobId,
        Attempt = 1,
        ObjectKey = $"gp/{jobId}/a1/features.ndjson",
        StoreReference = "gp-outputs",
        Provider = CloudStorageProvider.Local,
        Count = 1,
        Bytes = 32,
        Sha256 = new string('a', 64),
    }.Serialize();

    private static IGeoprocessingJobService CreateStreamJobService(string jobId, string streamRef)
    {
        var job = new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Succeeded,
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ArtifactReferences = [streamRef],
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                WorkloadName = "geometry.buffer",
            },
        };

        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync(jobId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>()).Returns(job);
        jobService.GetJobResultsAsync(jobId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(AnalysisResultPackage.CreateCompleted(
                "pkg-stream",
                new ResultSummary { Title = "Completed" },
                [],
                [],
                new ProvenanceRecord { Sources = [], ProcessDefinitions = [] }));
        return jobService;
    }

    private static async Task<DefaultHttpContext> InvokeContentEndpointAsync(WebApplication app, string jobId)
    {
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Single();

        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            Response = { Body = new MemoryStream() },
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/api/geoprocessing/jobs/{jobId}/artifacts/0/content";
        context.Request.RouteValues["jobId"] = jobId;
        context.Request.RouteValues["artifactIndex"] = "0";

        await endpoint.RequestDelegate!(context);
        return context;
    }

    private static ILoggerProvider CreateRecordingLoggerProvider(
        List<(LogLevel Level, string Message, Exception? Exception)> entries)
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        logger.When(item => item.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<Arg.AnyType>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<Arg.AnyType, Exception?, string>>()))
            .Do(call => entries.Add((
                (LogLevel)call.Args()[0]!,
                call.Args()[2]?.ToString() ?? string.Empty,
                call.Args()[3] as Exception)));

        var provider = Substitute.For<ILoggerProvider>();
        provider.CreateLogger(Arg.Any<string>()).Returns(logger);
        return provider;
    }

    private static async Task<DefaultHttpContext> ExecuteDownloadAsync(
        StagedObjectRasterOutputDescriptor descriptor,
        Stream storedStream)
    {
        await using var app = BuildDownloadApp(CreateJobService(descriptor), CreateOutputStore(descriptor, storedStream));
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Single();

        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            Response = { Body = new MemoryStream() },
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/api/geoprocessing/jobs/{descriptor.JobId}/artifacts/0/content";
        context.Request.RouteValues["jobId"] = descriptor.JobId;
        context.Request.RouteValues["artifactIndex"] = "0";

        await endpoint.RequestDelegate!(context);
        return context;
    }

    private static WebApplication BuildDownloadApp(
        IGeoprocessingJobService jobService,
        IGeoprocessingOutputObjectStore outputStore,
        Action<IServiceCollection>? configureServices = null)
    {
        var auth = Substitute.For<IOperatorAuthorizationEvaluator>();
        auth.EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<OperatorAuthorizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        var approval = Substitute.For<IOperatorApprovalEvaluator>();
        approval.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLogging();
        builder.Services.AddSingleton(jobService);
        builder.Services.AddSingleton(outputStore);
        configureServices?.Invoke(builder.Services);
        builder.Services.AddSingleton(new OperatorApprovalGate(auth, approval, NullLogger<OperatorApprovalGate>.Instance));
        var app = builder.Build();
        app.MapGeoprocessingOutputArtifactEndpoints();
        return app;
    }

    private static IGeoprocessingJobService CreateJobService(StagedObjectRasterOutputDescriptor descriptor)
    {
        var job = new ExecutionJobRecord
        {
            OperationId = descriptor.JobId,
            Status = ExecutionJobStatus.Succeeded,
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ArtifactReferences = [RasterOutputJson.Serialize(descriptor)],
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "local",
                WorkloadName = "raster.clip",
            },
        };

        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync(job.OperationId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(job);
        jobService.GetJobResultsAsync(job.OperationId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(AnalysisResultPackage.CreateCompleted(
                "pkg-1",
                new ResultSummary { Title = "Completed" },
                [],
                [],
                new ProvenanceRecord { Sources = [], ProcessDefinitions = [] }));
        return jobService;
    }

    private static IGeoprocessingOutputObjectStore CreateOutputStore(
        StagedObjectRasterOutputDescriptor descriptor,
        Stream storedStream)
    {
        var outputStore = Substitute.For<IGeoprocessingOutputObjectStore>();
        outputStore.Provider.Returns(CloudStorageProvider.Local);
        outputStore.StoreReference.Returns("gp-outputs");
        outputStore.TryAcquireReadLeaseAsync(descriptor.ObjectKey, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        outputStore.OpenReadAsync(descriptor.ObjectKey, Arg.Any<CancellationToken>())
            .Returns(storedStream);
        return outputStore;
    }

    private static StagedObjectRasterOutputDescriptor BuildDescriptor(
        string jobId,
        string mediaType,
        byte[] payload) => new()
        {
            JobId = jobId,
            AttemptNumber = 1,
            OutputName = "outputRaster",
            ProducingEngine = "gdal",
            Provider = CloudStorageProvider.Local,
            StoreReference = "gp-outputs",
            ObjectKey = $"gp/{jobId}/output.tif",
            Content = new RasterContentIdentity
            {
                MediaType = mediaType,
                SizeBytes = payload.Length,
                Checksum = new RasterChecksum(
                    "sha256",
                    Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()),
            },
        };

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async IAsyncEnumerable<VerifiedFeatureRow> ThrowingRows(Exception failure)
    {
        await Task.CompletedTask;
        throw failure;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private sealed class FailingSeekableMemoryStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public bool WasDisposed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new OperationCanceledException("client disconnected"));

        public override ValueTask DisposeAsync()
        {
            WasDisposed = true;
            return base.DisposeAsync();
        }
    }
}
