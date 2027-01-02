// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Microsoft.AspNetCore.WebUtilities;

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

    public required CogUnsupportedProblemWriter ProblemWriter { get; init; }

    public required ITileMatrixSetRegistry TileMatrixSets { get; init; }

    public ILicenseEntitlementService? LicenseEntitlementService { get; init; }
}

internal sealed class CogTileEndpointService
{
    private readonly ICogStore _store;
    private readonly CogTileResolver _resolver;
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly ILayerAccessAuthorizer _layerAccessAuthorizer;
    private readonly CogUnsupportedProblemWriter _problemWriter;
    private readonly ITileMatrixSetRegistry _tileMatrixSets;
    private readonly ILicenseEntitlementService? _licenseEntitlementService;

    public CogTileEndpointService(CogTileEndpointDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _store = dependencies.Store;
        _resolver = dependencies.Resolver;
        _graphProvider = dependencies.GraphProvider;
        _layerAccessAuthorizer = dependencies.LayerAccessAuthorizer;
        _problemWriter = dependencies.ProblemWriter;
        _tileMatrixSets = dependencies.TileMatrixSets;
        _licenseEntitlementService = dependencies.LicenseEntitlementService;
    }

    public async Task<IResult> HandleTileAsync(CogTileRouteInput route, CancellationToken cancellationToken)
    {
        var routeCheck = await ValidateTileRouteAsync(route).ConfigureAwait(false);
        if (routeCheck.Error is not null)
        {
            return routeCheck.Error;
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

        return await ResolveAdmittedTileAsync(route, new AdmittedTileTarget(registration, routeCheck), cancellationToken)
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

    private readonly record struct TileRouteValidation(
        string TileMatrixSetId,
        CogTileOutputFormat Format,
        RasterRenderSpec? RenderSpec)
    {
        public IResult? Error { get; private init; }

        public static TileRouteValidation Refused(IResult error) => new(string.Empty, default, null) { Error = error };
    }

    private readonly record struct AdmittedTileTarget(CogRegistration Registration, TileRouteValidation Route);

    private async Task<IResult> ResolveAdmittedTileAsync(
        CogTileRouteInput route,
        AdmittedTileTarget target,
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
        try
        {
            var outcome = await _resolver.ResolveStandaloneTileAsync(
                    BuildTileRequest(route, target),
                    cancellationToken)
                .ConfigureAwait(false);

            return await MapOutcomeToHttpResultAsync(route.Context, outcome, target.Route.RenderSpec).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionMapper.IsRetryableServiceUnavailable(ex))
        {
            return StandardErrorHelpers.CreateFromException(route.Context, ex);
        }
    }

    private async Task<TileRouteValidation> ValidateTileRouteAsync(CogTileRouteInput route)
    {
        if (ParsePublicFormat(route.Format) is not { } outputFormat)
        {
            return TileRouteValidation.Refused(StandardErrorHelpers.CreateBadRequest(
                route.Context,
                $"Unsupported tile format '{route.Format}'. Supported formats: png, jpg, webp."));
        }

        if (CogSupportMatrix.ResolveTileMatrixSetId(route.TileMatrixSetId, _tileMatrixSets) is not { } tileMatrixSetId)
        {
            return TileRouteValidation.Refused(await _problemWriter
                .CreateAsync(route.Context, CogSupportMatrix.UnregisteredTileMatrixSet(route.TileMatrixSetId, _tileMatrixSets), StatusCodes.Status501NotImplemented)
                .ConfigureAwait(false));
        }

        if (!IsInsideTileMatrix(tileMatrixSetId, route))
        {
            return TileRouteValidation.Refused(StandardErrorHelpers.CreateBadRequest(route.Context, "Invalid tile coordinates."));
        }

        var boundRender = BindRenderParameters(route.Context.Request.Query);
        return boundRender.Error is { } error
            ? TileRouteValidation.Refused(RasterRenderHttp.CreateBadRequest(route.Context, error))
            : new TileRouteValidation(tileMatrixSetId, outputFormat, boundRender.Spec);
    }

    internal static RasterRenderSpecBindResult BindRenderParameters(IQueryCollection query)
        => query.ContainsKey("format")
            ? RasterRenderSpecBindResult.Fail(
                RasterRenderErrorCodes.UnsupportedParameter,
                "Parameter 'format' is not supported on this endpoint; specify the format in the route extension.",
                ["format"])
            : RasterRenderHttp.BindQuery(query);

    private static CogStandaloneTileRequest BuildTileRequest(
        CogTileRouteInput route,
        AdmittedTileTarget target)
    {
        return new CogStandaloneTileRequest
        {
            Registration = target.Registration,
            TileMatrixSetId = target.Route.TileMatrixSetId,
            Tile = new TileIndex(route.Z, route.X, route.Y),
            OutputFormat = target.Route.Format,
            TenantId = TenantScopeHelpers.ResolveRequestTenantId(route.Context),
            AsyncRequested = IsAsyncOptIn(route.Context),
            RenderSpec = target.Route.RenderSpec,
        };
    }

    private async Task<IResult> MapOutcomeToHttpResultAsync(
        HttpContext context,
        CogStandaloneTileOutcome outcome,
        RasterRenderSpec? renderSpec)
    {
        if (outcome.AdmissionDenial is { } denial)
        {
            return RasterAdmissionHttpResults.ToHttpResult(context, denial);
        }

        if (outcome.Failure is { } failure)
        {
            return CreateFailureResult(context, failure);
        }

        if (outcome.RenderError is { } renderError)
        {
            return RasterRenderHttp.CreateBadRequest(context, renderError);
        }

        if (outcome.SupportFailure is { } supportFailure)
        {
            return await _problemWriter
                .CreateAsync(context, supportFailure, StatusCodes.Status501NotImplemented)
                .ConfigureAwait(false);
        }

        if (outcome.ReadFailed)
        {
            return CogTileRefusalHttpResults.CreateUnavailable(context);
        }

        if (outcome.Tile is not { } tile)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Tile not found for the registered cloud raster.");
        }

        ApplyTileHeaders(context, outcome, renderSpec);
        return Results.Bytes(tile.Data, tile.ContentType);
    }

    private static void ApplyTileHeaders(
        HttpContext context,
        CogStandaloneTileOutcome outcome,
        RasterRenderSpec? renderSpec)
    {
        var isCustomRender = renderSpec is { IsDefault: false };
        if (isCustomRender)
        {
            context.Response.Headers.CacheControl = "no-store";
        }

        if (!string.IsNullOrWhiteSpace(outcome.ObjectETag))
        {
            context.Response.Headers.ETag = isCustomRender && renderSpec?.CanonicalHash is { } hash
                ? FormatWeakEtag($"{outcome.ObjectETag.Trim().Trim('"')}-{hash}")
                : FormatWeakEtag(outcome.ObjectETag);
        }
    }

    private static IResult CreateFailureResult(HttpContext context, CogTileFailure failure)
    {
        var statusCode = failure.IsUnsupportedMedia ? StatusCodes.Status415UnsupportedMediaType : StatusCodes.Status400BadRequest;
        var payload = new CogUnsupportedCapabilityProblem
        {
            Type = $"https://honua.io/problems/{failure.Code.Replace('_', '-')}",
            Title = ReasonPhrases.GetReasonPhrase(statusCode),
            Status = statusCode,
            Detail = failure.Message,
            Instance = context.Request.Path.Value,
            Code = failure.Code,
            Disposition = failure.Reason.ToString(),
        };
        return Results.Json(
            payload,
            CogTileProblemJsonContext.Default.CogUnsupportedCapabilityProblem,
            contentType: RasterAdmissionHttpResults.ProblemMediaType,
            statusCode: statusCode);
    }

    private bool IsCloudCogEntitled()
        => _licenseEntitlementService?.CheckEntitlement("raster.cloud-cog-serving").IsActive ?? true;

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

    private bool IsInsideTileMatrix(string tileMatrixSetId, CogTileRouteInput route)
    {
        if (route.Z is < 0 or > 30 || route.X < 0 || route.Y < 0)
        {
            return false;
        }

        if (string.Equals(tileMatrixSetId, TileMatrixSetRegistry.WebMercatorQuadId, StringComparison.Ordinal))
        {
            var maxIndex = (1L << route.Z) - 1L;
            return route.X <= maxIndex && route.Y <= maxIndex;
        }

        return _tileMatrixSets.TryGetGeometry(tileMatrixSetId, route.Z, out var geometry)
            && geometry.FindLevel(route.Z) is { } level
            && route.X < level.MatrixWidth
            && route.Y < level.MatrixHeight;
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
