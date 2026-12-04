// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Serialization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Protocols.Cog;

internal readonly record struct CogTileRouteInput
{
    public required HttpContext Context { get; init; }

    public required long Id { get; init; }

    public required string TileMatrixSetId { get; init; }

    public required int Z { get; init; }

    public required int X { get; init; }

    public required int Y { get; init; }

    public required string Format { get; init; }
}

internal sealed record CogTileEndpointDependencies
{
    public required ICogStore Store { get; init; }

    public required CogTileResolver Resolver { get; init; }

    public required IMetadataV2GraphProvider GraphProvider { get; init; }

    public required ILayerAccessAuthorizer LayerAccessAuthorizer { get; init; }

    public ILicenseEntitlementService? LicenseEntitlementService { get; init; }
}

internal sealed class CogTileEndpointService
{
    private readonly ICogStore _store;
    private readonly CogTileResolver _resolver;
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly ILayerAccessAuthorizer _layerAccessAuthorizer;
    private readonly ILicenseEntitlementService? _licenseEntitlementService;

    public CogTileEndpointService(CogTileEndpointDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _store = dependencies.Store;
        _resolver = dependencies.Resolver;
        _graphProvider = dependencies.GraphProvider;
        _layerAccessAuthorizer = dependencies.LayerAccessAuthorizer;
        _licenseEntitlementService = dependencies.LicenseEntitlementService;
    }

    public async Task<IResult> HandleTileAsync(CogTileRouteInput route, CancellationToken cancellationToken)
    {
        var (outputFormat, routeError) = ValidateTileRoute(route);
        if (routeError is not null)
        {
            return routeError;
        }

        var registration = await _store.GetAsync(route.Id, cancellationToken).ConfigureAwait(false);
        var publication = registration is null
            ? null
            : await ResolvePublicationAsync(registration.LayerId, cancellationToken).ConfigureAwait(false);
        if (registration is null || publication is not { } target)
        {
            return StandardErrorHelpers.CreateNotFound(route.Context, "Cloud raster not found.");
        }

        var denied = await LayerIndexPublicationAuthorizer.AuthorizeEachQueryAsync(route.Context, target, cancellationToken)
            .ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        if (!IsCloudCogEntitled())
        {
            return StandardErrorHelpers.CreatePaymentRequired(
                route.Context,
                "Cloud COG serving requires an active raster.cloud-cog-serving entitlement.");
        }

        return await ResolveAdmittedTileAsync(route, (registration, outputFormat), cancellationToken)
            .ConfigureAwait(false);
    }

    // The publication is resolved and authorized from one snapshot, so a publication added in
    // between cannot widen access.
    private async Task<PublicationAuthTarget?> ResolvePublicationAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return CogPublicationBinding.Resolve(snapshot, storageLayerId) is { } publication
            ? new PublicationAuthTarget(snapshot, _layerAccessAuthorizer, [publication])
            : null;
    }

    private async Task<IResult> ResolveAdmittedTileAsync(
        CogTileRouteInput route,
        (Core.Features.Raster.Domain.CogRegistration Registration, CogTileOutputFormat OutputFormat) target,
        CancellationToken cancellationToken)
    {
        var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(route.Context, "cog.tile", cancellationToken)
            .ConfigureAwait(false);
        if (heavyError is not null)
        {
            return heavyError;
        }

        using var heavyScope = heavyLease;
        var outcome = await _resolver.ResolveStandaloneTileAsync(
                BuildTileRequest(route, target.Registration, target.OutputFormat),
                cancellationToken)
            .ConfigureAwait(false);

        return MapOutcomeToHttpResult(route.Context, outcome);
    }

    private static (CogTileOutputFormat Format, IResult? Error) ValidateTileRoute(CogTileRouteInput route)
    {
        if (ParsePublicFormat(route.Format) is not { } outputFormat)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(
                route.Context,
                $"Unsupported tile format '{route.Format}'. Supported formats: png, jpg, webp."));
        }

        var tmsSupport = CogSupportMatrix.EvaluateTileMatrixSet(route.TileMatrixSetId);
        if (!tmsSupport.IsSupported)
        {
            return (default, CreateUnsupportedCapabilityResult(route.Context, tmsSupport));
        }

        if (!TryValidateCoordinates(route.Z, route.Y, route.X))
        {
            return (default, StandardErrorHelpers.CreateBadRequest(route.Context, "Invalid tile coordinates."));
        }

        return (outputFormat, null);
    }

    private static CogStandaloneTileRequest BuildTileRequest(
        CogTileRouteInput route,
        Core.Features.Raster.Domain.CogRegistration registration,
        CogTileOutputFormat outputFormat)
    {
        return new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(route.Z, route.X, route.Y),
            OutputFormat = outputFormat,
            TenantId = TenantScopeHelpers.ResolveRequestTenantId(route.Context),
            AsyncRequested = IsAsyncOptIn(route.Context)
        };
    }

    private static IResult MapOutcomeToHttpResult(HttpContext context, CogStandaloneTileOutcome outcome)
    {
        if (outcome.AdmissionDenial is { } denial)
        {
            return RasterAdmissionHttpResults.ToHttpResult(context, denial);
        }

        if (outcome.SupportFailure is { } supportFailure)
        {
            return CreateUnsupportedCapabilityResult(context, supportFailure);
        }

        if (outcome.Tile is not { } tile)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Tile not found for the registered cloud raster.");
        }

        if (!string.IsNullOrWhiteSpace(outcome.ObjectETag))
        {
            context.Response.Headers.ETag = FormatWeakEtag(outcome.ObjectETag);
        }

        return Results.Bytes(tile.Data, tile.ContentType);
    }

    private bool IsCloudCogEntitled()
        => _licenseEntitlementService?.CheckEntitlement("raster.cloud-cog-serving").IsActive ?? true;

    private static IResult CreateUnsupportedCapabilityResult(HttpContext context, CogSupportEvaluation evaluation)
    {
        var payload = new CogUnsupportedCapabilityProblem
        {
            Type = "https://honua.io/problems/cog-unsupported-capability",
            Title = "Not Implemented",
            Status = StatusCodes.Status501NotImplemented,
            Detail = evaluation.Reason,
            Instance = context.Request.Path.Value,
            Code = evaluation.Code,
            Disposition = evaluation.Disposition.ToString(),
            Promotion = evaluation.PromotionProcessId is { } processId
                ? new CogPromotionHint
                {
                    ProcessId = processId,
                    SubmitUrl = RasterPromotionSpec.BuildExecutionUrl(processId),
                    Guidance = "Promote this raster to an asynchronous GDAL geoprocessing job to warp, transcode, or tile it into WebMercatorQuad."
                }
                : null
        };

        return Results.Json(
            payload,
            CogTileProblemJsonContext.Default.CogUnsupportedCapabilityProblem,
            contentType: RasterAdmissionHttpResults.ProblemMediaType,
            statusCode: StatusCodes.Status501NotImplemented);
    }

    private static CogTileOutputFormat? ParsePublicFormat(string format)
    {
        if (string.Equals(format, "png", StringComparison.OrdinalIgnoreCase))
        {
            return CogTileOutputFormat.Png;
        }

        if (string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return CogTileOutputFormat.Jpeg;
        }

        return string.Equals(format, "webp", StringComparison.OrdinalIgnoreCase)
            ? CogTileOutputFormat.WebP
            : null;
    }

    private static bool TryValidateCoordinates(int z, int y, int x)
    {
        if (z is < 0 or > 30 || x < 0 || y < 0)
        {
            return false;
        }

        var maxIndex = (1L << z) - 1L;
        return x <= maxIndex && y <= maxIndex;
    }

    private static bool IsAsyncOptIn(HttpContext context)
        => context.Request.Query.TryGetValue("async", out var raw)
            && string.Equals(raw.ToString(), "true", StringComparison.OrdinalIgnoreCase);

    private static string FormatWeakEtag(string rawEtag)
    {
        var trimmed = rawEtag.Trim().Trim('"');
        return string.Create(CultureInfo.InvariantCulture, $"W/\"{trimmed}\"");
    }
}

internal sealed class CogUnsupportedCapabilityProblem
{
    public required string Type { get; init; }

    public required string Title { get; init; }

    public required int Status { get; init; }

    public required string Detail { get; init; }

    public string? Instance { get; init; }

    public required string Code { get; init; }

    public required string Disposition { get; init; }

    public CogPromotionHint? Promotion { get; init; }
}

internal sealed class CogPromotionHint
{
    public required string ProcessId { get; init; }

    public required string SubmitUrl { get; init; }

    public required string Guidance { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CogUnsupportedCapabilityProblem))]
[JsonSerializable(typeof(CogPromotionHint))]
internal sealed partial class CogTileProblemJsonContext : JsonSerializerContext
{
}
