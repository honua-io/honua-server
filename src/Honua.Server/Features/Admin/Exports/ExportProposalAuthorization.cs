// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Authorization;

namespace Honua.Server.Features.Admin.Exports;

// The request a person is asked to approve, and the one that runs, for an Export of a Layer.
internal static class ExportProposalAuthorization
{
    internal const string AuthenticatedRequesterRequired = "An Export can only be proposed by a signed-in requester.";
    internal const string ExchangedTokenRefused = "An Export cannot be proposed with a token that was exchanged for another credential. Use that credential itself.";
    internal const string RequesterRefused = "The Layer is not published, or the requester does not have permission to export it.";

    // Returns why the proposal is refused, or null when the requester may export the Layer.
    // A Layer that does not exist and one that is hidden from the requester get the same answer.
    internal static async Task<string?> RefusalAsync(
        OperationGatewayRequest request, HttpContext? context, CancellationToken cancellationToken)
    {
        if (context is null || SignedInRequester(request, context) is not { } actor)
        {
            return AuthenticatedRequesterRequired;
        }

        // The requester's credential is read again when the Export runs, and a token's subject does not identify one.
        if (string.Equals(actor.AuthenticationScheme, PortalTokenAuthenticationExtensions.PortalTokenScheme, StringComparison.OrdinalIgnoreCase))
        {
            return ExchangedTokenRefused;
        }

        if (ReadRequest(request.Plan?.ExecutionPayload ?? request.ExecutionPayload) is not { } export)
        {
            return RequesterRefused;
        }

        var admitted = await context.RequestServices.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(context.User, context, AuthenticationExtensions.AdminPolicy).ConfigureAwait(false);
        if (!admitted.Succeeded)
        {
            return RequesterRefused;
        }

        var snapshot = await context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var plan = ExportCreateDefaults.ResolveSource(export, snapshot);
        if (plan.Source is null)
        {
            return plan.StatusCode == StatusCodes.Status404NotFound ? RequesterRefused : plan.Problem;
        }

        return await ExportAdminTenantAuthorization.AuthorizeCreateAsync(context, plan.Source, cancellationToken).ConfigureAwait(false) is null
            ? null
            : RequesterRefused;
    }

    private static CanonicalSecurityActorIdentity? SignedInRequester(OperationGatewayRequest request, HttpContext context)
        => context.User.Identity?.IsAuthenticated == true
            && !context.User.IsInRole(AdminApiKeyPermission.ApprovedOperationRole)
            && CanonicalSecurityActor.Resolve(context.User) is { IsDurablyRevalidatable: true } actor
            && actor.ActorId == request.RequestedBy
            ? actor
            : null;

    internal static bool MatchesPlan(EndpointFilterInvocationContext invocation, OperationProposalPlan plan)
        => ReadRequest(plan.ExecutionPayload) is { } approved
            && invocation.Arguments.OfType<ExportCreateRequest>().SingleOrDefault() == approved;

    private static ExportCreateRequest? ReadRequest(string? executionPayload)
    {
        if (executionPayload is null)
        {
            return null;
        }

        try
        {
            var parameters = JsonSerializer.Deserialize(
                executionPayload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload)?.Parameters;
            return parameters is null ? null : new ExportCreateRequest
            {
                Source = ReadSource(parameters.GetValueOrDefault("source")),
                ExportId = parameters.GetValueOrDefault("exportId"),
                IdentityField = parameters.GetValueOrDefault("identityField"),
                MinZoom = ReadInteger(parameters.GetValueOrDefault("minZoom")),
                MaxZoom = ReadInteger(parameters.GetValueOrDefault("maxZoom")),
                MaxTiles = ReadInteger(parameters.GetValueOrDefault("maxTiles"))
            };
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static ExportSourceRequest? ReadSource(string? json)
        => json is null ? null : JsonSerializer.Deserialize(json, ExportAdminJsonContext.Default.ExportSourceRequest);

    private static int? ReadInteger(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Null ? null : document.RootElement.GetInt32();
    }
}
