// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.Metadata.Caching;
using Honua.Server.Features.Console.Models;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Console;

// Unknown, expired, revoked, and ineligible tokens all return the same 404 and never disclose identity or titles, and success returns only presentation fields.
internal static class ConsoleSharePublicEndpoints
{
    // A single, constant denial body for every link-denial path so the responses
    // are byte-for-byte indistinguishable (no title/existence oracle).
    private const string LinkDeniedMessage = "Link not found or expired.";
    private const string EmbedDeniedMessage = "Embed token not found or expired.";
    private const string PublicItemDeniedMessage = "Shared item not found.";

    internal sealed class ConsoleSharePublicEndpointsLogCategory;

    public static void MapConsoleSharePublicEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // AllowAnonymous is deliberate: the opaque token authorizes the read, so
        // these routes intentionally bypass admin authorization. The decision is
        // declared here for authorization-policy tooling.
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/console/share")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Console")
            .AllowAnonymous()
            // NoCache is required, matching the open-data sibling: the share
            // token is the bearer of authorization and its tier, expiry and revocation
            // are mutable, so a stored 200 would keep a revoked or downgraded link
            // resolving for the cache TTL. Every request must re-resolve the token.
            .CacheOutput(static policy => policy.NoCache())
            // A link, item or embed revoked on another task is refused on the next request, not after this
            // task's next configuration poll.
            .WithMetadata(CurrentConfigurationRequiredMetadata.Instance);

        group.MapGet("/link/{token}", HandleResolvePublicLink)
            .WithDisplayName("Resolve Console Public-Link Token")
            .WithSummary("Resolves a public-link token to an anonymous-safe presentation projection. Unknown/expired/revoked tokens return 404 without leaking item identity.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/content/{id}", HandleResolvePublicContent)
            .WithDisplayName("Resolve Console Public Content Item")
            .WithSummary("Resolves a public-indexed content item to an anonymous-safe presentation projection. Private, missing, or no-longer-public items return 404 without leaking titles.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapPost("/embed/{token}/redeem", HandleRedeemEmbedToken)
            .WithDisplayName("Redeem Console Embed Token")
            .WithSummary("Redeems an embed token to an anonymous-safe embed resolution. Expired tokens or disabled embedding return 404.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));
    }

    private static async Task<Results<Ok<ApiResponse<ConsolePublicLinkResolutionResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleResolvePublicLink(
        string token,
        [FromServices] IConsoleContentStore contentStore,
        [FromServices] IConsoleShareStore shareStore,
        [FromServices] ILogger<ConsoleSharePublicEndpointsLogCategory> logger,
        HttpContext context)
    {
        try
        {
            var resolution = await shareStore.ResolvePublicLinkAsync(token, context.RequestAborted).ConfigureAwait(false);

            // Token unknown/expired/revoked, OR the tier was reverted so it no
            // longer covers public-link access — deny uniformly.
            if (resolution is null || !CoversPublicLink(resolution.AccessTier))
            {
                ConsoleShareEndpointsLog.PublicLinkResolveDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(LinkDeniedMessage));
            }

            var item = await contentStore.GetAsync(resolution.ItemId, context.RequestAborted).ConfigureAwait(false);
            if (item is null)
            {
                ConsoleShareEndpointsLog.PublicLinkResolveDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(LinkDeniedMessage));
            }

            // Public-indexed exposure follows membership. A later content update
            // that narrows visibility must not keep resolving the anonymous link.
            var effectiveTier = ConsoleShareMapper.CapToVisibility(resolution.AccessTier, item.Visibility);
            if (!CoversPublicLink(effectiveTier))
            {
                ConsoleShareEndpointsLog.PublicLinkResolveDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(LinkDeniedMessage));
            }

            ConsoleShareEndpointsLog.PublicLinkResolveGranted(logger, resolution.TokenId, resolution.ItemId);
            return TypedResults.Ok(ApiResponse<ConsolePublicLinkResolutionResponse>.CreateSuccess(new ConsolePublicLinkResolutionResponse
            {
                ItemId = item.Id,
                ItemType = item.ItemType,
                Title = item.Title,
                Summary = item.Description,
                AccessTier = effectiveTier,
                Endpoints = ConsoleShareMapper.BuildEndpoints(item.Id),
            }));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: this is the anonymous
        // public-link resolution endpoint; logs and returns a generic 500 problem
        // response. Never surface raw exception detail on the anonymous surface.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "share.public.link", ex);
            return TypedResults.Problem(
                title: "Console public-link resolution failed",
                detail: "An internal error occurred while resolving the public-link token.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<ConsolePublicLinkResolutionResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleResolvePublicContent(
        string id,
        [FromServices] IConsoleContentStore contentStore,
        [FromServices] IConsoleShareStore shareStore,
        [FromServices] ILogger<ConsoleSharePublicEndpointsLogCategory> logger,
        HttpContext context)
    {
        try
        {
            var item = await contentStore.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
            if (item is null)
            {
                ConsoleShareEndpointsLog.PublicContentResolveDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(PublicItemDeniedMessage));
            }

            var state = await shareStore.GetAsync(id, context.RequestAborted).ConfigureAwait(false);
            var effectiveTier = ConsoleShareMapper.ResolveEffectiveTier(state, item);
            if (effectiveTier != ConsoleShareAccessTier.PublicIndexed)
            {
                ConsoleShareEndpointsLog.PublicContentResolveDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(PublicItemDeniedMessage));
            }

            ConsoleShareEndpointsLog.PublicContentResolveGranted(logger, item.Id);
            return TypedResults.Ok(ApiResponse<ConsolePublicLinkResolutionResponse>.CreateSuccess(new ConsolePublicLinkResolutionResponse
            {
                ItemId = item.Id,
                ItemType = item.ItemType,
                Title = item.Title,
                Summary = item.Description,
                AccessTier = effectiveTier,
                Endpoints = ConsoleShareMapper.BuildEndpoints(item.Id),
            }));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: this is the anonymous
        // public-content resolution endpoint; logs and returns a generic 500 problem
        // response. Never surface raw exception detail on the anonymous surface.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "share.public.content", ex);
            return TypedResults.Problem(
                title: "Console public content resolution failed",
                detail: "An internal error occurred while resolving the public content item.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<ConsoleEmbedRedeemResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>> HandleRedeemEmbedToken(
        string token,
        [FromServices] IConsoleContentStore contentStore,
        [FromServices] IConsoleShareStore shareStore,
        [FromServices] ILogger<ConsoleSharePublicEndpointsLogCategory> logger,
        HttpContext context)
    {
        try
        {
            var resolution = await shareStore.RedeemEmbedTokenAsync(token, context.RequestAborted).ConfigureAwait(false);
            if (resolution is null)
            {
                ConsoleShareEndpointsLog.EmbedRedeemDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(EmbedDeniedMessage));
            }

            var item = await contentStore.GetAsync(resolution.ItemId, context.RequestAborted).ConfigureAwait(false);
            if (item is null)
            {
                ConsoleShareEndpointsLog.EmbedRedeemDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(EmbedDeniedMessage));
            }

            // Re-verify the share state and effective access tier against current item visibility:
            // downgrading the item or share tier to Private must immediately block anonymous embed redemption.
            var state = await shareStore.GetAsync(resolution.ItemId, context.RequestAborted).ConfigureAwait(false);
            if (!IsEmbedRedeemAllowed(state, item, resolution.Audience))
            {
                ConsoleShareEndpointsLog.EmbedRedeemDenied(logger);
                return TypedResults.NotFound(ApiResponse<object>.Failure(EmbedDeniedMessage));
            }

            ConsoleShareEndpointsLog.EmbedRedeemGranted(logger, resolution.TokenId, resolution.ItemId, resolution.Audience);
            return TypedResults.Ok(ApiResponse<ConsoleEmbedRedeemResponse>.CreateSuccess(BuildEmbedRedeemResponse(item, resolution)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: this is the anonymous
        // embed-token redemption endpoint; logs and returns a generic 500 problem
        // response. Never surface raw exception detail on the anonymous surface.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConsoleEndpointsLog.EndpointFailed(logger, "share.public.embed", ex);
            return TypedResults.Problem(
                title: "Console embed redemption failed",
                detail: "An internal error occurred while redeeming the embed token.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static bool IsEmbedRedeemAllowed(
        ConsoleShareState? state,
        ConsoleContentItem item,
        ConsoleEmbedAudience audience)
        => state is not null
            && state.EmbedEnabled
            && state.EmbedAudience == audience
            && ConsoleShareMapper.ResolveEffectiveTier(state, item) != ConsoleShareAccessTier.Private;

    private static ConsoleEmbedRedeemResponse BuildEmbedRedeemResponse(
        ConsoleContentItem item,
        ConsoleEmbedTokenResolution resolution)
        => new()
        {
            ItemId = item.Id,
            ItemType = item.ItemType,
            Title = item.Title,
            Audience = resolution.Audience,
            ExpiresAt = resolution.ExpiresAt,
            Endpoints = ConsoleShareMapper.BuildEndpoints(item.Id),
        };

    private static bool CoversPublicLink(ConsoleShareAccessTier tier)
        => tier is ConsoleShareAccessTier.PublicLink or ConsoleShareAccessTier.PublicIndexed;
}
