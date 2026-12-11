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

    internal static PinnedDnsHandlerOptions PinnedDnsOptions { get; } = new()
    {
        Messages = new PinnedDnsFailureMessages(
            "The basemap host resolves to a private, loopback, or unresolvable network address, which is not allowed.",
            "Unable to connect to the basemap host."),
    };

    public static void MapBasemapTileProxyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGroup("/api/v{version:apiVersion}/admin/server/basemap")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Configuration")
            .RequireAdminAuthorization()
            .MapGet("/tiles/{z:int}/{x:int}/{y:int}", HandleGetTile)
            .WithName("GetDefaultBasemapTile")
            .WithDisplayName("Get Default Basemap Tile");
    }

    private static async Task<IResult> HandleGetTile(
        int z,
        int x,
        int y,
        HttpContext context,
        [FromServices] IRuntimeServerSettingsStore store,
        [FromServices] IHttpClientFactory clients)
    {
        if (!IsTileInRange(z, x, y))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Tile out of range",
                detail: $"z must be between 0 and {MaxZoom}, and x and y between 0 and 2^z - 1.");
        }

        var settings = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        if (settings?.DefaultBasemapUrl is not { } template)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "No default basemap",
                detail: "No default basemap is configured.");
        }

        if (!Uri.TryCreate(ResolveTileUrl(template, settings.BasemapToken, z, x, y), UriKind.Absolute, out var upstream)
            || upstream.Scheme != Uri.UriSchemeHttps)
        {
            return UpstreamFailed();
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, upstream);
            using var response = await clients.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode
                || contentType is null
                || !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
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
            return TypedResults.File(tile, contentType);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
            && !context.RequestAborted.IsCancellationRequested)
        {
            return UpstreamFailed();
        }
    }

    internal static string ResolveTileUrl(string template, string? token, int z, int x, int y)
        => template
            .Replace("{z}", z.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{x}", x.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{y}", y.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{token}", Uri.EscapeDataString(token ?? string.Empty), StringComparison.Ordinal);

    private static bool IsTileInRange(int z, int x, int y)
    {
        if (z is < 0 or > MaxZoom)
        {
            return false;
        }

        var tilesPerAxis = 1L << z;
        return x >= 0 && y >= 0 && x < tilesPerAxis && y < tilesPerAxis;
    }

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
