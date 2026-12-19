// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Serialization;
using Honua.Core.Configuration;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.TileCachePackage.Abstractions;
using Honua.Core.Features.TileCachePackage.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Honua.Core.Features.Security;
using Honua.Core.Features.TileCachePackage.Services;
using Honua.Import.FileImport;

namespace Honua.Import.TileCachePackage;

internal static class TileCachePackageEndpoints
{
    internal const string BackgroundImportUnavailableMessage =
        "Packages above the in-request import size run as background jobs, which need shared file storage and durable job storage.";

    private const string PackageNotStagedMessage = "The package could not be staged for background import.";

    // Fallback when Limits options are not registered. Matches Imports.MaxTilePackageSize.
    internal const long DefaultMaxPackageBytes = 2L * 1024 * 1024 * 1024;

    public static void MapTileCachePackageEndpoints(
        this WebApplication app,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.All;

        if (plane.IncludesAdmin)
        {
            MapTileCachePackageAdminEndpoints(app);
        }

        if (plane.IncludesPublic)
        {
            MapTileCachePackageServeEndpoints(app);
        }
    }

    private static void MapTileCachePackageAdminEndpoints(WebApplication app)
    {
        var importGroup = app.MapGroup("/api/v{version:apiVersion}/admin/import/tile-package")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("TileCachePackageImport")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = importGroup.MapPost("/", HandleImport)
            .WithName("ImportTileCachePackage")
            .WithSummary("Import an Esri tile/vector-tile cache package (.tpk/.tpkx/.vtpk) into Honua's tile catalog and bind it to a served tileset")
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .AddOpenApiOperationTransformer(TileCachePackageImportQuery.DescribeTypedParametersAsync)
            .DisableAntiforgery();
    }

    private static void MapTileCachePackageServeEndpoints(WebApplication app)
    {
        // Serving binding. Each request binds the cache to the layer it was written for and
        // requires that layer's read authorization (ImportedTileCacheAccess), so a public
        // layer's cache stays anonymous and a protected layer's cache does not. A denied or
        // unbound cache answers exactly like a missing one: the cache id is derivable from
        // non-secret inputs, so a distinct 401/403 would confirm the cache exists.
        var serveGroup = app.MapGroup("/tiles/imported")
            .WithTags("TileCachePackageServe");

        _ = serveGroup.MapGet("/{tileCacheId}", HandleGetTileSet)
            .WithName("GetImportedTileSet")
            .WithSummary("Get TileJSON-style metadata for an imported tile-cache package");

        _ = serveGroup.MapGet("/{tileCacheId}/{z:int}/{x:int}/{y:int}", HandleGetTile)
            .WithName("GetImportedTile")
            .WithSummary("Get a single tile served from an imported tile-cache package");
    }

    private static async Task<IResult> HandleImport(HttpContext context, [AsParameters] TileCachePackageImportQuery query)
    {
        var parse = query.Parse();
        if (parse.Parameters is not { } parameters)
        {
            return Results.BadRequest(parse.Error);
        }

        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var maxPackageBytes = context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value.Imports.MaxTilePackageSize
            ?? DefaultMaxPackageBytes;

        // Resolve the import service from the request scope rather than as a route-handler
        // parameter. The service is provider-specific (registered only when the active
        // data provider supplies it) so declaring it as a parameter would make the minimal
        // API request-delegate factory infer it as a JSON body parameter on hosts where it
        // is absent, which fails app startup when the source-generated JSON resolver cannot
        // produce metadata for the service type.
        var importService = context.RequestServices.GetRequiredService<TileCachePackageImportService>();

        var resolvedFileName = string.IsNullOrWhiteSpace(parameters.FileName)
            ? DeriveFileNameFromContentType(context.Request.ContentType)
            : parameters.FileName;

        if (resolvedFileName is null)
        {
            return Results.BadRequest(
                "Unable to determine the package format. Provide a 'fileName' query parameter ending in .tpk, .tpkx, or .vtpk.");
        }

        // Stream the request body to a bounded temp file so the ZIP archive can be
        // read with random access without buffering the whole package in memory.
        // The name is server-generated ("honua-tpk-{guid}.tmp", not derived from the
        // caller-supplied fileName) and the file is created exclusively and owner-only.
        var tempPath = PrivateTempFile.NewPath("honua-tpk-", ".tmp");
        try
        {
            BoundedCopyResult copy;
            await using (var temp = PrivateTempFile.Create(tempPath, FileOptions.SequentialScan))
            {
                copy = await CopyBoundedAsync(context.Request.Body, temp, maxPackageBytes, cancellationToken).ConfigureAwait(false);
            }

            var written = copy.BytesWritten;
            if (written == 0 && !copy.ExceededLimit)
            {
                return Results.BadRequest("Request body is empty; upload the package bytes as the request body.");
            }

            if (copy.ExceededLimit)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var queueInBackground = !parameters.DryRun && written > BackgroundJobThresholdBytes(context);
            await using var package = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);

            var importRequest = new TileCachePackageImportRequest
            {
                Package = package,
                FileName = resolvedFileName,
                TilesetId = parameters.TilesetId,
                MinZoom = parameters.MinZoom,
                MaxZoom = parameters.MaxZoom,
                DryRun = parameters.DryRun
            };

            await ImportIdempotency.RunAsync(context, new ImportIdempotentCall
            {
                Operation = "tile-package",
                ComputeFingerprint = () => ImportRequestFingerprint.ComputeAsync(
                    new ImportFingerprintSource { FilePath = tempPath, Options = DescribeOptions(importRequest) },
                    cancellationToken),
                Execute = async () => await (queueInBackground
                        ? await QueueImportAsync(context, importRequest).ConfigureAwait(false)
                        : await ExecuteImportAsync(context, importService, importRequest).ConfigureAwait(false))
                    .ExecuteAsync(context).ConfigureAwait(false),
            }, cancellationToken).ConfigureAwait(false);
            return Results.Empty;
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static (string Name, string? Value)[] DescribeOptions(TileCachePackageImportRequest request) =>
    [
        ("fileName", request.FileName),
        ("tilesetId", request.TilesetId),
        ("minZoom", request.MinZoom?.ToString(CultureInfo.InvariantCulture)),
        ("maxZoom", request.MaxZoom?.ToString(CultureInfo.InvariantCulture)),
        ("dryRun", request.DryRun ? "true" : "false"),
    ];

    private static long BackgroundJobThresholdBytes(HttpContext context)
        => (context.RequestServices.GetService<ImportLimits>() ?? new ImportLimits()).BackgroundJobThresholdBytes;

    // A package above the in-request threshold is staged in shared storage and imported by a durable
    // job, so its size never runs into the request timeout.
    private static async Task<IResult> QueueImportAsync(HttpContext context, TileCachePackageImportRequest request)
    {
        var jobs = context.RequestServices.GetService<TileCachePackageImportJobs>();
        var storage = context.RequestServices.GetService<ICloudFileStorage>();
        if (jobs is not { CanQueue: true } || storage is null)
        {
            return Results.Problem(detail: BackgroundImportUnavailableMessage, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var staged = await storage.UploadAsync(StagingUpload(request, tenantId), context.RequestAborted).ConfigureAwait(false);
        if (!staged.Success || staged.File is null)
        {
            return Results.Problem(detail: PackageNotStagedMessage, statusCode: StatusCodes.Status500InternalServerError);
        }

        var jobId = Guid.NewGuid().ToString("N");
        await jobs.SubmitAsync(new TileCachePackageImportJobRequest
        {
            JobId = jobId,
            PackageFileId = staged.File.FileId,
            FileName = request.FileName,
            TilesetId = request.TilesetId,
            MinZoom = request.MinZoom,
            MaxZoom = request.MaxZoom,
            TenantId = tenantId,
        }, context.RequestAborted).ConfigureAwait(false);
        return Accepted(jobId);
    }

    private static FileUploadRequest StagingUpload(TileCachePackageImportRequest request, string? tenantId) => new()
    {
        TenantId = tenantId,
        Content = request.Package,
        FileName = request.FileName,
        ContentType = "application/octet-stream",
        SizeBytes = request.Package.Length,
        TimeToLive = TimeSpan.FromDays(1),
        Folder = "imports",
    };

    private static IResult Accepted(string jobId) => Results.Json(
        new TileCachePackageImportJobAccepted
        {
            JobId = jobId,
            StatusUrl = $"/api/v1/admin/operations/{jobId}",
            CancelUrl = $"/api/v1/admin/operations/{jobId}/cancel",
        },
        TileCachePackageJsonContext.Default.TileCachePackageImportJobAccepted,
        statusCode: StatusCodes.Status202Accepted);

    private static async Task<IResult> ExecuteImportAsync(
        HttpContext context,
        TileCachePackageImportService importService,
        TileCachePackageImportRequest request)
    {
        try
        {
            var result = await importService.ImportAsync(request, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context)).ConfigureAwait(false);
            return Results.Json(ToApiResult(result), TileCachePackageJsonContext.Default.TileCachePackageImportApiResult);
        }
        catch (Exception ex) when (DescribeImportFailure(ex) is not null)
        {
            return MapImportFailure(context, request.TilesetId, ex);
        }
    }

    private static IResult MapImportFailure(HttpContext context, string tilesetId, Exception ex)
    {
        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Honua.Import.TileCachePackage");
        if (logger is not null)
        {
            if (ex is IOException and not EndOfStreamException)
            {
                TileCachePackageEndpointsLog.ImportIoFailed(logger, tilesetId, ex);
            }
            else
            {
                TileCachePackageEndpointsLog.ImportRejected(logger, tilesetId, ex);
            }
        }

        return Results.BadRequest(DescribeImportFailure(ex));
    }

    internal static string? DescribeImportFailure(Exception ex) => ex switch
    {
        ArgumentException => "The tile-cache package import parameters are invalid.",
        NotSupportedException => "The uploaded tile-cache package format is not supported.",
        InvalidDataException => "The uploaded file is not a valid tile-cache package.",
        IOException => "The uploaded file is not a readable tile-cache package.",
        _ => null,
    };

    private static async Task<IResult> HandleGetTileSet(
        string tileCacheId,
        HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        var reader = context.RequestServices.GetRequiredService<IImportedTileCacheReader>();
        var info = await reader.GetTileCacheAsync(tileCacheId, cancellationToken).ConfigureAwait(false);
        if (info is null ||
            !await ImportedTileCacheAccess.CanReadAsync(context, info.LayerIdentifier, cancellationToken).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context).TrimEnd('/');
        var tileTemplate = $"{baseUrl}/tiles/imported/{Uri.EscapeDataString(info.TileCacheId)}/{{z}}/{{x}}/{{y}}";

        var json = new TileCachePackageTileSetJson
        {
            TileJson = "3.0.0",
            Name = info.Title ?? info.LayerIdentifier,
            DataType = info.DataType,
            TileMatrixSet = info.TileMatrixSet,
            Format = info.TileFormat,
            MinZoom = info.MinZoom,
            MaxZoom = info.MaxZoom,
            Tiles = [tileTemplate]
        };

        return Results.Json(json, TileCachePackageJsonContext.Default.TileCachePackageTileSetJson);
    }

    private static async Task<IResult> HandleGetTile(
        string tileCacheId,
        int z,
        int x,
        int y,
        HttpContext context)
    {
        var cancellationToken = context.RequestAborted;

        if (z < 0 || x < 0 || y < 0)
        {
            return Results.BadRequest("Tile coordinates must be non-negative.");
        }

        var reader = context.RequestServices.GetRequiredService<IImportedTileCacheReader>();
        var info = await reader.GetTileCacheAsync(tileCacheId, cancellationToken).ConfigureAwait(false);
        if (info is null ||
            !await ImportedTileCacheAccess.CanReadAsync(context, info.LayerIdentifier, cancellationToken).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        var tile = await reader.GetTileAsync(tileCacheId, z, x, y, cancellationToken).ConfigureAwait(false);
        if (tile is null)
        {
            return Results.NotFound();
        }

        return new EncodedTileResult(
            tile.Content,
            tile.ContentType,
            TileCachePackageTileEncoding.ContentEncoding(tile.Content));
    }

    private static string? DeriveFileNameFromContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        // Vendor content types occasionally carry the format; otherwise we cannot
        // infer the extension and require the caller to pass fileName.
        if (contentType.Contains("vtpk", StringComparison.OrdinalIgnoreCase))
        {
            return "package.vtpk";
        }

        if (contentType.Contains("tpkx", StringComparison.OrdinalIgnoreCase))
        {
            return "package.tpkx";
        }

        if (contentType.Contains("tpk", StringComparison.OrdinalIgnoreCase))
        {
            return "package.tpk";
        }

        return null;
    }

    internal readonly record struct BoundedCopyResult(long BytesWritten, bool ExceededLimit);

    internal static async Task<BoundedCopyResult> CopyBoundedAsync(
        Stream source,
        Stream destination,
        long limit,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (read > limit - total)
            {
                return new BoundedCopyResult(total, ExceededLimit: true);
            }

            total += read;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return new BoundedCopyResult(total, ExceededLimit: false);
    }

    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup; the OS temp sweeper reclaims any residue.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private static TileCachePackageImportApiResult ToApiResult(TileCachePackageImportResult result) => new()
    {
        Success = result.Success,
        TileCacheId = result.TileCacheId,
        StorageFormat = result.StorageFormat,
        DataType = result.DataType,
        ContentType = result.ContentType,
        TileMatrixSet = result.TileMatrixSet,
        MinZoom = result.MinZoom,
        MaxZoom = result.MaxZoom,
        TilesImported = result.TilesImported,
        TilesSkipped = result.TilesSkipped,
        DryRun = result.DryRun,
        ServeUrl = result.TileCacheId is null ? null : $"/tiles/imported/{result.TileCacheId}",
        Assumption = result.Assumption
    };

    private sealed class EncodedTileResult(byte[] content, string contentType, string? contentEncoding) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = contentType;
            if (!string.IsNullOrEmpty(contentEncoding))
            {
                httpContext.Response.Headers.ContentEncoding = contentEncoding;
                httpContext.Response.Headers.Append("Vary", "Accept-Encoding");
            }

            httpContext.Response.ContentLength = content.Length;
            return httpContext.Response.Body.WriteAsync(content, httpContext.RequestAborted).AsTask();
        }
    }
}

internal sealed record TileCachePackageImportApiResult
{
    public required bool Success { get; init; }

    public string? TileCacheId { get; init; }

    public required string StorageFormat { get; init; }

    public required string DataType { get; init; }

    public required string ContentType { get; init; }

    public required string TileMatrixSet { get; init; }

    public required int MinZoom { get; init; }

    public required int MaxZoom { get; init; }

    public required int TilesImported { get; init; }

    public required int TilesSkipped { get; init; }

    public required bool DryRun { get; init; }

    public string? ServeUrl { get; init; }

    public string? Assumption { get; init; }
}

internal sealed record TileCachePackageTileSetJson
{
    [JsonPropertyName("tilejson")]
    public required string TileJson { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("dataType")]
    public required string DataType { get; init; }

    [JsonPropertyName("tileMatrixSet")]
    public required string TileMatrixSet { get; init; }

    [JsonPropertyName("format")]
    public required string Format { get; init; }

    [JsonPropertyName("minzoom")]
    public required int MinZoom { get; init; }

    [JsonPropertyName("maxzoom")]
    public required int MaxZoom { get; init; }

    [JsonPropertyName("tiles")]
    public required string[] Tiles { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TileCachePackageImportApiResult))]
[JsonSerializable(typeof(TileCachePackageTileSetJson))]
[JsonSerializable(typeof(TileCachePackageImportJobRequest))]
[JsonSerializable(typeof(TileCachePackageImportJobAccepted))]
internal sealed partial class TileCachePackageJsonContext : JsonSerializerContext
{
}

internal static partial class TileCachePackageEndpointsLog
{
    [LoggerMessage(EventId = 119100, Level = LogLevel.Warning, Message = "Tile-cache package import rejected for tileset {TilesetId}.")]
    public static partial void ImportRejected(ILogger logger, string tilesetId, Exception exception);

    [LoggerMessage(EventId = 119101, Level = LogLevel.Error, Message = "Tile-cache package import encountered an I/O error for tileset {TilesetId}.")]
    public static partial void ImportIoFailed(ILogger logger, string tilesetId, Exception exception);
}
