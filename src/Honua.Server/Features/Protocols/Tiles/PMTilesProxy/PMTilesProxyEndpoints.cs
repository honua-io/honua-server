// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Infrastructure.FileStorage;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Honua.Server.Features.Protocols.Tiles.PMTilesProxy;

// A retired or rebound source is not found.
internal static partial class PMTilesProxyEndpoints
{
    private const string PMTilesContentType = "application/vnd.pmtiles";

    public static IEndpointRouteBuilder MapPMTilesProxyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapMethods(
                "/api/v1/tiles/pmtiles/{*artifactId}",
                ["GET", "HEAD"],
                HandleProxy)
            .WithName("PMTilesProxy")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithDisplayName("PMTiles Range Proxy")
            .WithSummary("Range-proxied access to a published PMTiles artifact")
            .WithDescription("Serves a published PMTiles artifact to callers authorized for its current source layer, with HTTP range support for MapLibre and PMTiles browser clients.")
            .WithTags("Tiles", "PMTiles")
            // Every read must evaluate the current source policy, including after a
            // previously public publication becomes restricted or is retired.
            .CacheOutput(policy => policy.NoCache())
            .Produces(StatusCodes.Status304NotModified)
            .Produces(StatusCodes.Status412PreconditionFailed)
            .Produces(StatusCodes.Status501NotImplemented)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        return endpoints;
    }

    internal static async Task<IResult> HandleProxy(
        string artifactId,
        HttpContext context,
        [FromServices] PMTilesProxyService service,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
        {
            return TypedResults.NotFound();
        }

        var (resolution, resolveError) = await TryReadStorageAsync(
            () => service.ResolveAsync(artifactId, cancellationToken),
            context).ConfigureAwait(false);
        if (resolveError is not null)
        {
            return resolveError;
        }

        if (!resolution.Exists || resolution.Metadata is null)
        {
            return TypedResults.NotFound();
        }

        var metadata = resolution.Metadata;
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var binding = service.BindSource(snapshot, metadata);
        if (!binding.IsServable)
        {
            var logger = loggerFactory.CreateLogger(typeof(PMTilesProxyEndpoints));
            if (binding.Kind == PMTilesSourceBindingKind.UnboundRefused)
            {
                LogUnboundArchiveRefused(logger, artifactId);
            }
            else
            {
                LogSourceNotResolved(logger, artifactId);
            }

            return TypedResults.NotFound();
        }

        if (binding.Source is { } source)
        {
            if (!TenantScopeHelpers.IsPublicationVisible(context, source.Publication, source.Resource, source.Service))
            {
                return TypedResults.NotFound();
            }
            var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context,
                source.Resource,
                AuthorizationOperation.Export,
                source.Service,
                cancellationToken).ConfigureAwait(false);
            var archive = new ImmutableArchive(source.Resource, ImmutableArchiveReadPolicy.ReadScope(metadata.Metadata));
            using var layerScope = LayerDefinitionFilterScope.Push(source.Publication);
            var refusal = accessError ?? await ImmutableArchiveReadPolicy.RequireReadScopeAsync(
                context, archive, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }
        }

        var response = context.Response;
        var conditions = ArtifactHttpConditions.Evaluate(context, metadata);
        if (conditions.StatusCode is { } statusCode)
        {
            return TypedResults.StatusCode(statusCode);
        }
        response.ContentType = string.IsNullOrWhiteSpace(metadata.ContentType)
            ? PMTilesContentType
            : metadata.ContentType;

        if (string.Equals(context.Request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            response.ContentLength = metadata.SizeBytes;
            return TypedResults.Empty;
        }

        return await WriteBodyAsync(
            new ProxyBodyWrite
            {
                ArtifactId = artifactId,
                Context = context,
                Service = service,
                Metadata = metadata,
                RangeHeader = conditions.RangeHeader,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct ProxyBodyWrite
    {
        public required string ArtifactId { get; init; }
        public required HttpContext Context { get; init; }
        public required PMTilesProxyService Service { get; init; }
        public required Honua.Core.Features.Infrastructure.Domain.CloudFile Metadata { get; init; }
        public string? RangeHeader { get; init; }
    }

    private static async Task<IResult> WriteBodyAsync(ProxyBodyWrite write, CancellationToken cancellationToken)
    {
        var (rangeResult, rangeError) = await TryReadStorageAsync(
            () => write.Service.ReadRangeAsync(write.Metadata, write.RangeHeader, cancellationToken),
            write.Context).ConfigureAwait(false);
        if (rangeError is not null)
        {
            return rangeError;
        }

        return rangeResult.Outcome switch
        {
            ArtifactRangeOutcome.RevisionChanged or ArtifactRangeOutcome.Unsupported or ArtifactRangeOutcome.NotFound
                => ArtifactHttpConditions.ReadFailure(write.Context, rangeResult.Outcome),
            ArtifactRangeOutcome.Unsatisfiable => WriteUnsatisfiable(write.Context, rangeResult.TotalSize),
            ArtifactRangeOutcome.TooLarge => StandardErrorHelpers.CreatePayloadTooLarge(
                write.Context,
                $"The requested bytes of artifact '{write.ArtifactId}' ({rangeResult.TotalSize:N0} bytes) exceed what this server " +
                "returns in one response. Request a smaller byte range (this endpoint advertises Accept-Ranges: bytes)."),
            ArtifactRangeOutcome.Partial => await WritePartialAsync(write.Context, rangeResult, cancellationToken).ConfigureAwait(false),
            _ => await WriteFullAsync(write, cancellationToken).ConfigureAwait(false),
        };
    }

    private static StatusCodeHttpResult WriteUnsatisfiable(HttpContext context, long totalSize)
    {
        context.Response.Headers[HeaderNames.ContentRange] = $"bytes */{totalSize}";
        return TypedResults.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
    }

    private static async Task<IResult> WritePartialAsync(
        HttpContext context,
        ArtifactRangeResult rangeResult,
        CancellationToken cancellationToken)
    {
        var response = context.Response;
        response.Headers[HeaderNames.ContentRange] = $"bytes {rangeResult.Start}-{rangeResult.End}/{rangeResult.TotalSize}";
        response.StatusCode = StatusCodes.Status206PartialContent;
        response.ContentLength = rangeResult.Payload?.LongLength ?? 0L;
        if (rangeResult.Payload is { Length: > 0 })
        {
            await response.Body.WriteAsync(rangeResult.Payload, cancellationToken).ConfigureAwait(false);
        }
        return TypedResults.Empty;
    }

    private static async Task<IResult> WriteFullAsync(ProxyBodyWrite write, CancellationToken cancellationToken)
    {
        var (fullResult, fullError) = await TryReadStorageAsync(
            () => write.Service.ReadFullAsync(write.Metadata, cancellationToken),
            write.Context).ConfigureAwait(false);
        if (fullError is not null)
        {
            return fullError;
        }

        return fullResult.Outcome != ArtifactRangeOutcome.Full
            ? ArtifactHttpConditions.ReadFailure(write.Context, fullResult.Outcome)
            : Results.Stream(fullResult.Stream!, write.Context.Response.ContentType, enableRangeProcessing: false);
    }

    private static async Task<(T Value, IResult? Error)> TryReadStorageAsync<T>(
        Func<Task<T>> operation,
        HttpContext context)
    {
        try
        {
            return (await operation().ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ExceptionMapper.IsRetryableServiceUnavailable(ex))
        {
            return (default!, StandardErrorHelpers.CreateFromException(context, ex));
        }
    }

    [LoggerMessage(
        EventId = 6541,
        Level = LogLevel.Information,
        Message = "PMTiles archive {ArtifactId} has no source binding (no layerId/serviceId/publicationId metadata) and was not served. Set FileStorage:PMTilesPublish:AllowAnonymousUnboundArchives=true to serve operator-provisioned archives.")]
    private static partial void LogUnboundArchiveRefused(ILogger logger, string artifactId);

    [LoggerMessage(
        EventId = 6542,
        Level = LogLevel.Information,
        Message = "PMTiles archive {ArtifactId} names a source that does not resolve to one routable publication and was not served.")]
    private static partial void LogSourceNotResolved(ILogger logger, string artifactId);
}
