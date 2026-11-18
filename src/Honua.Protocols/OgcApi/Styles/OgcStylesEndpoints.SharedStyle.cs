// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Api.Styles.Models;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Honua.Protocols.Ogc.Api.Styles;

public static partial class OgcStylesEndpoints
{
    private static async Task<IResult> GetSharedStyleImpact(
        string styleId,
        HttpContext context,
        IOgcStyleProjection projection)
    {
        var graph = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var accessError = await AuthorizeStyleAsync(context, styleId, graph, context.RequestAborted).ConfigureAwait(false);
        if (accessError is not null)
        {
            return accessError;
        }

        var authorization = context.RequestServices.GetRequiredService<IAuthorizationService>();
        var allowed = await authorization.AuthorizeAsync(context.User, AuthenticationExtensions.AdminPolicy).ConfigureAwait(false);
        var consumers = context.RequestServices.GetService<ISharedStyleConsumerIndex>();
        var impact = await projection.GetSharedStyleImpactAsync(styleId, consumers, context.RequestAborted).ConfigureAwait(false);
        if (impact is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Style '{styleId}' not found.");
        }

        var response = ToImpactResponse(impact) with { CanEdit = allowed.Succeeded };
        var json = JsonSerializer.Serialize(response, OgcStylesJsonContext.Default.SharedStyleImpactResponse);
        return new VersionedTextResult(json, MediaTypes.Json, impact.EntityTag);
    }

    private static SharedStyleImpactResponse ToImpactResponse(SharedStyleImpact impact) =>
        new()
        {
            StyleId = impact.StyleId,
            StyleVersion = impact.ReportedVersion,
            Etag = impact.EntityTag,
            ContentHash = impact.ContentHash,
            ImpactHash = impact.ImpactHash,
            Associations = impact.Associations.Select(ToAssociationResponse).ToArray(),
            Consumers = impact.Consumers.Select(ToConsumerResponse).ToArray(),
            CanEdit = false,
            ImpactComplete = impact.ImpactComplete
        };

    private static SharedStyleAssociationResponse ToAssociationResponse(SharedStyleAssociation association) =>
        new()
        {
            ResourceId = association.ResourceId,
            Name = association.Name,
            Title = association.Title,
            ServiceId = association.ServiceId
        };

    private static SharedStyleConsumerResponse ToConsumerResponse(SharedStyleConsumerRow consumer) =>
        new()
        {
            Kind = consumer.Kind,
            ItemId = consumer.ItemId,
            PackageKey = consumer.PackageKey,
            ContentHash = consumer.ContentHash,
            PublicationState = consumer.PublicationState,
            VersionId = consumer.VersionId,
            DraftId = consumer.DraftId,
            Generation = consumer.Generation,
            IsCurrent = consumer.IsCurrent
        };

    // Headers are optional. A save that sends neither stays the unconditional manage-styles PUT.
    // A presented If-Match or impact hash that is not the current review is 412 and is not stored.
    private static async Task<IResult?> RejectStaleStyleAsync(
        string styleId,
        HttpContext context,
        IOgcStyleProjection projection)
    {
        var hasMatch = context.Request.Headers.ContainsKey(HeaderNames.IfMatch);
        var hasImpact = context.Request.Headers.ContainsKey("X-Honua-Style-Impact");
        if (!hasMatch && !hasImpact)
        {
            return null;
        }

        var consumers = context.RequestServices.GetService<ISharedStyleConsumerIndex>();
        var impact = await projection.GetSharedStyleImpactAsync(styleId, consumers, context.RequestAborted).ConfigureAwait(false);
        var presentedImpact = context.Request.Headers["X-Honua-Style-Impact"].ToString();
        if (impact is null
            || (hasMatch && !IfMatchAllows(context.Request.Headers.IfMatch, impact.EntityTag))
            || (hasImpact && !string.Equals(presentedImpact, impact.ImpactHash, StringComparison.Ordinal)))
        {
            return StandardErrorHelpers.CreatePreconditionFailed(
                context,
                "The shared style changed. Reload it and review the current impact before saving.");
        }

        return null;
    }

    private static string? StoredStyleEntityTag(OgcStylesheet stylesheet)
    {
        if (stylesheet.CanonicalMapLibreJson is not { Length: > 0 } canonical)
        {
            return null;
        }

        return SharedStyleIdentity.EntityTag(stylesheet.StoredVersion, SharedStyleIdentity.ContentHash(canonical));
    }

    private static bool IfMatchAllows(StringValues header, string currentEntityTag)
    {
        if (header.Count == 0
            || !EntityTagHeaderValue.TryParseList(header, out IList<EntityTagHeaderValue>? tags)
            || tags is null
            || !EntityTagHeaderValue.TryParse(currentEntityTag, out var current))
        {
            return false;
        }

        foreach (var tag in tags)
        {
            if (tag.IsWeak)
            {
                continue;
            }

            if (tag.Equals(EntityTagHeaderValue.Any) || tag.Compare(current, useStrongComparison: true))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class VersionedTextResult : IResult
    {
        private readonly string _content;
        private readonly string _mediaType;
        private readonly string? _entityTag;

        public VersionedTextResult(string content, string mediaType, string? entityTag)
        {
            _content = content;
            _mediaType = mediaType;
            _entityTag = entityTag;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = _mediaType + "; charset=utf-8";
            if (_entityTag is not null && EntityTagHeaderValue.TryParse(_entityTag, out var parsed))
            {
                httpContext.Response.GetTypedHeaders().ETag = parsed;
            }

            await httpContext.Response.WriteAsync(_content, Encoding.UTF8).ConfigureAwait(false);
        }
    }
}
