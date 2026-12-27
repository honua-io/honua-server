// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

// Fetches default-basemap tiles for Console Maps so the provider token stays on the server. The only upstream
// is the URL a platform administrator configured; the caller chooses nothing but the tile coordinates.
internal static class BasemapTileProxyEndpoints
{
    internal const string HttpClientName = "basemap-tile-proxy";
    internal const string TileRouteTemplate = "/api/v1/admin/server/basemap/tiles/{z}/{x}/{y}";
    internal const int MaxTileBytes = 4 * 1024 * 1024;
    private const int MaxZoom = 24;
    private const string TileSandboxCsp = "default-src 'none'; sandbox";

    private static readonly HashSet<string> AllowedTileMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/webp",
        "image/avif",
        "image/gif",
        "image/tiff",
    };

    internal static PinnedDnsHandlerOptions PinnedDnsOptions { get; } = new()
    {
        Messages = new PinnedDnsFailureMessages(
            "The basemap host resolves to a private, loopback, or unresolvable network address, which is not allowed.",
            "Unable to connect to the basemap host."),
    };

    public static void MapBasemapTileProxyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/server/basemap")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Configuration")
            .RequireAdminAuthorization();

        group.MapGet("/tiles/{z:int}/{x:int}/{y:int}", HandleGetTile)
            .WithName("GetDefaultBasemapTile")
            .WithDisplayName("Get Default Basemap Tile");
    }

    private static async Task<IResult> HandleGetTile([AsParameters] BasemapTileQuery request, HttpContext context)
    {
        var tile = new TileCoordinate(request.Z, request.X, request.Y);
        if (!tile.IsInRange(MaxZoom))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Tile out of range",
                detail: $"z must be between 0 and {MaxZoom}, and x and y between 0 and 2^z - 1.");
        }

        var settings = await request.Store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        if (settings?.DefaultBasemapUrl is not { } template)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No default basemap",
                detail: "No default basemap is configured.");
        }

        if (!Uri.TryCreate(ResolveTileUrl(template, settings.BasemapToken, tile), UriKind.Absolute, out var upstream)
            || upstream.Scheme != Uri.UriSchemeHttps)
        {
            return UpstreamFailed();
        }

        return await FetchTileAsync(request.Clients.CreateClient(HttpClientName), upstream, context).ConfigureAwait(false);
    }

    private static async Task<IResult> FetchTileAsync(HttpClient client, Uri upstream, HttpContext context)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, upstream);
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode
                || contentType is null
                || !AllowedTileMediaTypes.Contains(contentType)
                || response.Content.Headers.ContentLength > MaxTileBytes)
            {
                return UpstreamFailed();
            }

            var tile = await ReadBoundedAsync(response.Content, context.RequestAborted).ConfigureAwait(false);
            if (tile is null)
            {
                return UpstreamFailed();
            }

            context.Response.Headers.CacheControl = "private, max-age=300";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = TileSandboxCsp;
            return TypedResults.File(tile, contentType);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
            && !context.RequestAborted.IsCancellationRequested)
        {
            return UpstreamFailed();
        }
    }

    internal static string ResolveTileUrl(string template, string? token, TileCoordinate tile)
        => template
            .Replace("{z}", tile.Z.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{x}", tile.X.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{y}", tile.Y.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{token}", Uri.EscapeDataString(token ?? string.Empty), StringComparison.Ordinal);

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxTileBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ProblemHttpResult UpstreamFailed()
        => TypedResults.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Basemap tile unavailable",
            detail: "The basemap provider did not return the tile.");
}

internal readonly record struct TileCoordinate(int Z, int X, int Y)
{
    public bool IsInRange(int maxZoom)
    {
        if (Z < 0 || Z > maxZoom)
        {
            return false;
        }

        var tilesPerAxis = 1L << Z;
        return X >= 0 && Y >= 0 && X < tilesPerAxis && Y < tilesPerAxis;
    }
}

internal sealed class BasemapTileQuery
{
    [FromRoute(Name = "z")]
    public int Z { get; init; }

    [FromRoute(Name = "x")]
    public int X { get; init; }

    [FromRoute(Name = "y")]
    public int Y { get; init; }

    [FromServices]
    public IRuntimeServerSettingsStore Store { get; init; } = null!;

    [FromServices]
    public IHttpClientFactory Clients { get; init; } = null!;
}
