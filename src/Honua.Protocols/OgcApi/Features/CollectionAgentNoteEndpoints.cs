// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Api.Features;

internal static class CollectionAgentNoteEndpoints
{
    private const string OgcFeaturesProtocolName = "OgcFeatures";

    public static IEndpointRouteBuilder MapCollectionAgentNoteEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // HANDLER-AUTHORIZED: ValidateCollectionWithAccessV2Async enforces tenant visibility,
        // protocol enablement, access policies (401/403/404), and caller-scoped field masks.
        endpoints.MapGet("/ogc/features/collections/{collectionId}/agents", HandleGetCollectionAgentNote)
            .WithDisplayName("OGC API Features Collection Agent Note")
            .WithName("CollectionAgentNote")
            .WithSummary("Get catalog-derived agent note for a published collection")
            .WithDescription("Returns the live honua.agent-note/v1 document for the collection, honoring caller access policies, disabled protocols, and field masks.")
            .WithTags("OGC API Features")
            .Produces<AgentNoteDocument>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .AllowAnonymous();

        return endpoints;
    }

    private static async Task<IResult> HandleGetCollectionAgentNote(
        string collectionId,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider)
    {
        SetNoStoreHeaders(context);

        var validationError = OgcCommonUtilities.ValidateQueryParameters(
            context.Request,
            OgcFeaturesUtilities.AllowedQueryParameters.Metadata);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        var requestedId = context.RequestServices.GetRequiredService<IRouteParameterValidator>()
            .ValidateCollectionId(context);
        if (!requestedId.IsValid || string.IsNullOrWhiteSpace(requestedId.Value))
        {
            return StandardErrorHelpers.CreateBadRequest(context, requestedId.ErrorMessage ?? "Collection ID is required.");
        }

        try
        {
            return await BuildAgentNoteResultAsync(requestedId.Value, context, graphProvider).ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (ResourceNotFoundException)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Collection '{requestedId.Value}' not found.");
        }
    }

    private static async Task<IResult> BuildAgentNoteResultAsync(
        string collectionId,
        HttpContext context,
        IMetadataV2GraphProvider graphProvider)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            collectionId,
            requiredProtocol: OgcFeaturesProtocolName,
            preferExactPublicationId: true,
            preferAdvertisedCollectionId: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation.ErrorResult!;
        }

        var rawResource = validation.Resource!;
        var baseHiddenCount = rawResource.HiddenSchemaFieldNames().Count;
        var visibleResource = await CallerVisibleSchema
            .HideMaskedFieldsAsync(context, rawResource, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var note = LayerAgentNoteGenerator.Generate(new LayerAgentNoteInput
        {
            Snapshot = snapshot,
            Service = validation.Service!,
            Publication = validation.Publication!,
            VisibleResource = visibleResource,
            HasCallerFieldMasks = visibleResource.HiddenSchemaFieldNames().Count > baseHiddenCount,
            AdvertisedCollectionId = LayerValidationHelpers.AdvertisedCollectionId(snapshot, validation.Publication!, rawResource),
        });

        return Results.Json(note, AgentNoteJsonContext.Default.AgentNoteDocument, MediaTypes.Json);
    }

    private static void SetNoStoreHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.Expires = "0";
    }
}
