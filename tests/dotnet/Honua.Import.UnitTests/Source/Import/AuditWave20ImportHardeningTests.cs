// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Asp.Versioning;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Import.UnitTests.Source.Import;

public sealed class AuditWave20ImportHardeningTests
{
    private const int OverflowTimeoutSeconds = 4_294_968;

    [UnitTest]
    public async Task OgcTileCacheExport_WhenBodyReadCanceled_RethrowsOperationCanceledException()
    {
        await using var app = await BuildAppAsync(static a => a.MapOgcTileCacheExportEndpoints());
        var endpoint = FindEndpoint(app, "ExportOgcTileCache");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var context = CreateJsonContext(app.Services, "{}", cts.Token);
        context.Request.Body = new CancelingReadStream(cts.Token);

        var act = () => endpoint.RequestDelegate!(context);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private const string MinimalInventoryJson =
        """{"sourceKind":"ogc-wcs","source":{"displayName":"WCS","baseUrl":"https://wcs.example.test/wcs","product":"GeoServer","version":"2.0.1","serviceType":"WCS"},"authPosture":{"mode":"anonymous","credentialsSupplied":false,"accessConfirmed":true},"scanCompleteness":{"status":"complete"},"summary":{},"overallCompatibility":{"level":"compatible","reason":"ok"}}""";

    [UnitTheory]
    [InlineData("ExportOgcTileCache", """{"serviceUrl":"https://wmts.example.test/wmts","dryRun":true,"requestTimeoutSeconds":4294968}""")]
    [InlineData("ImportOgcApiFeaturesCollection", """{"serviceUrl":"https://features.example.test/ogc","collectionId":"roads","targetSchema":"public","timeoutSeconds":4294968}""")]
    [InlineData("ImportOgcCoverages", $$"""{"serviceType":"wcs","serviceUrl":"https://wcs.example.test/wcs","inventory":{{MinimalInventoryJson}},"timeoutSeconds":4294968}""")]
    [InlineData("ImportOgcCoverages", $$"""{"serviceType":"wcs","serviceUrl":"https://wcs.example.test/wcs","inventory":{{MinimalInventoryJson}},"timeoutSeconds":0}""")]
    [InlineData("ImportOgcWcsCoverages", $$"""{"serviceUrl":"https://wcs.example.test/wcs","inventory":{{MinimalInventoryJson}},"timeoutSeconds":4294968}""")]
    [InlineData("ImportOgcWcsCoverages", $$"""{"serviceUrl":"https://wcs.example.test/wcs","inventory":{{MinimalInventoryJson}},"timeoutSeconds":-5}""")]
    public async Task MigrationEndpoint_WithOutOfRangeTimeout_ReturnsBadRequest(string routeName, string body)
    {
        await using var app = await BuildAppAsync(static a =>
        {
            a.MapOgcTileCacheExportEndpoints();
            a.MapOgcApiFeaturesImportEndpoints();
            a.MapOgcCoverageImportEndpoints();
            a.MapOgcWcsImportEndpoints();
        });
        var endpoint = FindEndpoint(app, routeName);
        var context = CreateJsonContext(app.Services, body, CancellationToken.None);

        await endpoint.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var text = await ReadResponseBodyAsync(context);
        text.Should().ContainEquivalentOf("timeout");
    }

    [UnitTest]
    public async Task MigrationScannerEndpoint_WithOverflowTimeout_ReturnsBadRequest()
    {
        await using var app = await BuildAppAsync(static a => a.MapMigrationScannerEndpoints());
        var endpoint = FindEndpoint(app, "ScanMigrationSource");
        var body = JsonSerializer.Serialize(new
        {
            sourceKind = "ogc-wfs",
            sourceUrl = "https://wfs.example.test/wfs",
            timeoutSeconds = OverflowTimeoutSeconds
        });
        var context = CreateJsonContext(app.Services, body, CancellationToken.None);

        await endpoint.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var text = await ReadResponseBodyAsync(context);
        text.Should().ContainEquivalentOf("timeout");
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(OverflowTimeoutSeconds)]
    public async Task GeoservicesDiscoverEndpoint_WithOutOfRangeTimeout_ReturnsBadRequest(int timeoutSeconds)
    {
        await using var app = await BuildAppAsync(static a => a.MapGeoservicesImportEndpoints());
        var endpoint = FindEndpoint(app, "DiscoverGeoservicesService");
        var body = JsonSerializer.Serialize(new
        {
            serviceUrl = "https://services.example.test/arcgis/rest/services/Demo/FeatureServer",
            timeoutSeconds
        });
        var context = CreateJsonContext(app.Services, body, CancellationToken.None);

        await endpoint.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var text = await ReadResponseBodyAsync(context);
        text.Should().ContainEquivalentOf("timeout");
    }

    private static async Task<WebApplication> BuildAppAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddApiVersioning(o => o.DefaultApiVersion = new ApiVersion(1, 0));
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ILicenseEntitlementService, AllowAllEntitlementService>();
        var app = builder.Build();
        map(app);
        await Task.CompletedTask;
        return app;
    }

    private static RouteEndpoint FindEndpoint(WebApplication app, string routeName)
        => ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .First(e => string.Equals(e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName, routeName, StringComparison.Ordinal));

    private static DefaultHttpContext CreateJsonContext(IServiceProvider services, string json, CancellationToken aborted)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            RequestAborted = aborted
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadResponseBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private sealed class AllowAllEntitlementService : ILicenseEntitlementService
    {
        public LicenseSnapshot GetSnapshot() => throw new NotSupportedException();

        public LicenseEntitlementDecision CheckEntitlement(string entitlementKey) => new(
            entitlementKey, true, HonuaEdition.Enterprise, LicenseValidationState.Valid, null, string.Empty);
    }

    private sealed class CancelingReadStream(CancellationToken token) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new OperationCanceledException(token);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new OperationCanceledException(token));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
