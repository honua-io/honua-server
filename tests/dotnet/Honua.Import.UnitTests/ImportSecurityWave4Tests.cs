// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Asp.Versioning;
using FluentAssertions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Import.UnitTests;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class ImportSecurityWave4Tests
{
    [UnitTest]
    public async Task UploadObjectEndpoint_MultiTenantMode_DeniesTenantAdminAndAllowsPlatformAdmin()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddApiVersioning(options => options.DefaultApiVersion = new ApiVersion(1, 0));
        builder.Services.Configure<TenantContextOptions>(options => options.Enabled = true);
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireRole("admin"));
        });

        await using var app = builder.Build();
        app.MapImportEndpoints(CreateImportOperationDefinitions());

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

        await AssertPlatformAdminOnlyAsync(
            app,
            endpoints,
            ["ImportFileFromObjectStoreV1", "ImportFileFromObjectStoreV1MethodNotAllowed"]);
    }

    [UnitTest]
    public async Task GeoservicesImportEndpoints_MultiTenantMode_DenyTenantAdminAndAllowPlatformAdmin()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddApiVersioning(options => options.DefaultApiVersion = new ApiVersion(1, 0));
        builder.Services.Configure<TenantContextOptions>(options => options.Enabled = true);
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireRole("admin"));
        });

        await using var app = builder.Build();
        app.MapGeoservicesImportEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

        await AssertPlatformAdminOnlyAsync(
            app,
            endpoints,
            [
                "DiscoverGeoservicesService",
                "StartGeoservicesImport",
                "ListGeoservicesImportJobs",
                "GetGeoservicesImportJobStatus",
                "CancelGeoservicesImportJob",
            ]);
    }

    [UnitTest]
    public async Task ParseMultipartImportUpload_UnknownField_RejectedEagerlyBeforeReadingTrailingSections()
    {
        const string boundary = "wave4-import-boundary";
        var prefix = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"TableName\"\r\n\r\nparcels\r\n" +
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"unknown_field_bomb\"\r\n\r\n");
        var trailingTail = new byte[128 * 1024];
        Array.Fill(trailingTail, (byte)'A');
        using var trackingStream = new TrackingBodyStream(prefix, trailingTail);

        var context = CreateMultipartContext(boundary, trackingStream);
        var parseResult = await InvokeParseMultipartImportUploadAsync(context);

        GetProperty<object?>(parseResult, "Request").Should().BeNull();
        GetProperty<int?>(parseResult, "StatusCode").Should().Be(StatusCodes.Status400BadRequest);
        GetProperty<string?>(parseResult, "ErrorMessage").Should().Contain("unknown_field_bomb");
        trackingStream.TotalBytesRead.Should().BeLessThan(prefix.Length + 8192,
            "unknown multipart fields must be rejected eagerly without buffering trailing payload");
    }

    [UnitTest]
    public async Task ParseMultipartImportUpload_ExcessiveSectionCount_Returns400()
    {
        const string boundary = "wave4-sections-boundary";
        var sb = new StringBuilder();
        for (var i = 0; i < MultipartParsingHelpers.MaxMultipartSections + 2; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"--{boundary}\r\nContent-Disposition: invalid-header\r\n\r\nignored\r\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"--{boundary}--\r\n");
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        var context = CreateMultipartContext(boundary, body);

        var parseResult = await InvokeParseMultipartImportUploadAsync(context);

        GetProperty<object?>(parseResult, "Request").Should().BeNull();
        GetProperty<int?>(parseResult, "StatusCode").Should().Be(StatusCodes.Status400BadRequest);
        GetProperty<string?>(parseResult, "ErrorMessage").Should().Be(MultipartParsingHelpers.TooManySectionsMessage);
    }

    [UnitTest]
    public async Task ParseMultipartImportUpload_CumulativeFormFieldBytesExceedingLimit_Returns400()
    {
        const string boundary = "wave4-total-bytes-boundary";
        var largeValue = new string('x', MultipartParsingHelpers.MaxFormFieldBytes - 100);
        string[] knownFields = ["TableName", "TargetSchema", "SourceLayer", "Encoding", "KeyField"];
        var sb = new StringBuilder();
        foreach (var field in knownFields)
        {
            sb.Append(CultureInfo.InvariantCulture, $"--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"\r\n\r\n{largeValue}\r\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"--{boundary}--\r\n");
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        var context = CreateMultipartContext(boundary, body);

        var parseResult = await InvokeParseMultipartImportUploadAsync(context);

        GetProperty<object?>(parseResult, "Request").Should().BeNull();
        GetProperty<int?>(parseResult, "StatusCode").Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task ParseRasterMultipartUpload_UnknownField_RejectedEagerlyBeforeReadingTrailingSections()
    {
        const string boundary = "wave4-raster-boundary";
        var prefix = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"name\"\r\n\r\ndem\r\n" +
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"unexpected_raster_opt\"\r\n\r\n");
        var trailingTail = new byte[128 * 1024];
        Array.Fill(trailingTail, (byte)'B');
        using var trackingStream = new TrackingBodyStream(prefix, trailingTail);

        var context = CreateMultipartContext(boundary, trackingStream);
        var parseResult = await InvokeParseRasterMultipartUploadAsync(context);

        GetProperty<object?>(parseResult, "Request").Should().BeNull();
        GetProperty<int?>(parseResult, "StatusCode").Should().Be(StatusCodes.Status400BadRequest);
        GetProperty<string?>(parseResult, "ErrorMessage").Should().Contain("unexpected_raster_opt");
        trackingStream.TotalBytesRead.Should().BeLessThan(prefix.Length + 8192,
            "unknown raster multipart fields must be rejected eagerly before buffering their body");
    }

    [UnitTest]
    public async Task ParseRasterMultipartUpload_ExcessiveSectionCount_Returns400()
    {
        const string boundary = "wave4-raster-sections";
        var sb = new StringBuilder();
        for (var i = 0; i < MultipartParsingHelpers.MaxMultipartSections + 2; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"--{boundary}\r\nContent-Disposition: invalid-header\r\n\r\nignored\r\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"--{boundary}--\r\n");
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        var context = CreateMultipartContext(boundary, body);

        var parseResult = await InvokeParseRasterMultipartUploadAsync(context);

        GetProperty<object?>(parseResult, "Request").Should().BeNull();
        GetProperty<int?>(parseResult, "StatusCode").Should().Be(StatusCodes.Status400BadRequest);
        GetProperty<string?>(parseResult, "ErrorMessage").Should().Be(MultipartParsingHelpers.TooManySectionsMessage);
    }

    [UnitTest]
    public async Task ParseRasterMultipartUpload_CumulativeFormFieldBytesExceedingLimit_Returns400()
    {
        const string boundary = "wave4-raster-total-bytes";
        var largeValue = new string('y', MultipartParsingHelpers.MaxFormFieldBytes - 100);
        string[] knownFields = ["layerId", "name", "description", "srid", "acquisitionDate"];
        var sb = new StringBuilder();
        foreach (var field in knownFields)
        {
            sb.Append(CultureInfo.InvariantCulture, $"--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"\r\n\r\n{largeValue}\r\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"--{boundary}--\r\n");
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        var context = CreateMultipartContext(boundary, body);

        var parseResult = await InvokeParseRasterMultipartUploadAsync(context);

        GetProperty<object?>(parseResult, "Request").Should().BeNull();
        GetProperty<int?>(parseResult, "StatusCode").Should().Be(StatusCodes.Status400BadRequest);
    }

    private static async Task AssertPlatformAdminOnlyAsync(
        WebApplication app,
        List<RouteEndpoint> endpoints,
        string[] expectedRouteNames)
    {
        var tenantAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "tenant-a-admin"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim("tid", "tenant-a"),
        ], "TestAuth"));

        var platformAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "platform-admin"),
            new Claim(ClaimTypes.Role, "admin"),
        ], "TestAuth"));

        var authService = app.Services.GetRequiredService<IAuthorizationService>();
        var policyProvider = app.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        foreach (var routeName in expectedRouteNames)
        {
            var endpoint = endpoints.FirstOrDefault(e =>
                string.Equals(e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName, routeName, StringComparison.Ordinal));
            endpoint.Should().NotBeNull($"route '{routeName}' must be registered");

            var authorizeData = endpoint!.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var inlinePolicies = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>();
            var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData, inlinePolicies);
            policy.Should().NotBeNull($"route '{routeName}' must declare authorization policies");

            var tenantContext = new DefaultHttpContext { RequestServices = app.Services, User = tenantAdmin };
            var tenantResult = await authService.AuthorizeAsync(tenantAdmin, tenantContext, policy!);
            tenantResult.Succeeded.Should().BeFalse($"tenant-bound admin must be denied on '{routeName}'");

            var platformContext = new DefaultHttpContext { RequestServices = app.Services, User = platformAdmin };
            var platformResult = await authService.AuthorizeAsync(platformAdmin, platformContext, policy!);
            platformResult.Succeeded.Should().BeTrue($"platform admin must remain allowed on '{routeName}'");
        }
    }

    private static DefaultHttpContext CreateMultipartContext(string boundary, Stream body)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = $"multipart/form-data; boundary={boundary}";
        context.Request.Body = body;
        return context;
    }

    private static async Task<object> InvokeParseMultipartImportUploadAsync(HttpContext context)
    {
        var method = typeof(ImportEndpoints).GetMethod(
            "ParseMultipartImportUploadAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(
            null,
            [context, new StubFileImportService(), 1024L * 1024L, 1024L * 1024L, CancellationToken.None])!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static async Task<object> InvokeParseRasterMultipartUploadAsync(HttpContext context)
    {
        var method = typeof(RasterImportEndpoints).GetMethod(
            "ParseRasterMultipartUploadAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(
            null,
            [context, new StubRasterImportService(), 1024L * 1024L, CancellationToken.None])!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static T? GetProperty<T>(object instance, string name)
        => (T?)instance.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(instance);

    private static IReadOnlyList<IAdminHttpOperationDefinition> CreateImportOperationDefinitions() =>
    [
        new StubOperationDefinition("admin.import.formats", HttpMethod.Get, "/import/formats", "GetSupportedFileFormatsV1"),
        new StubOperationDefinition("admin.import.preview", HttpMethod.Post, "/import/preview", "PreviewFileV1"),
        new StubOperationDefinition("admin.import.preview-url", HttpMethod.Post, "/import/preview-url", "PreviewFileFromUrlV1"),
        new StubOperationDefinition("admin.import.upload", HttpMethod.Post, "/import/upload", "ImportFileV1"),
        new StubOperationDefinition("admin.import.upload-url", HttpMethod.Post, "/import/upload-url", "ImportFileFromUrlV1"),
        new StubOperationDefinition("admin.import.upload-object", HttpMethod.Post, "/import/upload-object", "ImportFileFromObjectStoreV1"),
        new StubOperationDefinition("admin.import.uploads.progress", HttpMethod.Get, "/import/uploads/{uploadId}/progress", "GetUploadProgressV1"),
        new StubOperationDefinition("admin.import.jobs.list", HttpMethod.Get, "/import/jobs", "GetActiveImportJobsV1"),
        new StubOperationDefinition("admin.import.jobs.get", HttpMethod.Get, "/import/jobs/{jobId}", "GetImportJobStatusV1"),
        new StubOperationDefinition("admin.import.jobs.cancel", HttpMethod.Post, "/import/jobs/{jobId}/cancel", "CancelImportJobV1"),
        new StubOperationDefinition("admin.import.limits", HttpMethod.Get, "/import/limits", "GetImportLimitsV1"),
    ];

    private sealed class StubOperationDefinition(
        string operationId,
        HttpMethod method,
        string path,
        string openApiOperationId) : IAdminHttpOperationDefinition
    {
        public string OperationId { get; } = operationId;
        public string Title { get; } = operationId;
        public HttpMethod Method { get; } = method;
        public string Path { get; } = path;
        public string OpenApiOperationId { get; } = openApiOperationId;
        public OperationSideEffectClass SideEffect => OperationSideEffectClass.ReadOnly;
        public OperationBlastRadiusClass BlastRadius => OperationBlastRadiusClass.ResourceScope;
        public bool SupportsDryRun => false;
        public string? DryRunPath => null;
        public HttpMethod? DryRunMethod => null;
        public string? ContentType => null;
        public OperationApprovalModel? ApprovalModel => null;
        public OperationClass OperationClass => OperationClass.DataImport;
    }

    private sealed class TrackingBodyStream(byte[] firstChunk, byte[] secondChunk) : Stream
    {
        private readonly byte[] _combined = [.. firstChunk, .. secondChunk];
        private int _position;

        public long TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _combined.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            // No-op: read-only test stream.
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = _combined.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            // Cap chunk size to 4096 so MultipartReader cannot drain the whole tail in one read.
            var toRead = Math.Min(Math.Min(count, remaining), 4096);
            Buffer.BlockCopy(_combined, _position, buffer, offset, toRead);
            _position += toRead;
            TotalBytesRead += toRead;
            return toRead;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var remaining = _combined.Length - _position;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            var toRead = Math.Min(Math.Min(buffer.Length, remaining), 4096);
            _combined.AsSpan(_position, toRead).CopyTo(buffer.Span);
            _position += toRead;
            TotalBytesRead += toRead;
            return ValueTask.FromResult(toRead);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubFileImportService : IFileImportService
    {
        public ImportLimits Limits => ImportLimits.Default;
        public SupportedFileFormat? DetectFormat(string fileName) => SupportedFileFormat.GeoJson;
        public string[] GetSupportedExtensions() => [".geojson"];
        public Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FilePreview> PreviewFileAsync(FilePreviewRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<ImportResult> ImportFileAsync(ImportRequest request, IProgress<ImportProgress>? progress, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StubRasterImportService : IRasterImportService
    {
        public SupportedRasterFormat? DetectFormat(string fileName) => SupportedRasterFormat.GeoTiff;
        public string[] GetSupportedExtensions() => [".tif", ".tiff"];
        public Task<RasterImportResult> ImportAsync(
            RasterImportRequest request,
            IProgress<RasterImportProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
