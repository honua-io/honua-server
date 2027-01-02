// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Validation;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;

namespace Honua.Server.Features.Admin;

// The change to a Layer's style that a person is asked to approve, and the one that runs.
internal static class LayerStyleProposalAuthorization
{
    internal const string SetOperationId = "admin.layer.style.set";
    internal const string ImportSldOperationId = "admin.layer.style.import-sld";
    internal const string SignedInRequesterRequired = "A change to a Layer's style can only be proposed by a signed-in requester.";
    internal const string RequesterRefused =
        "The Layer is not published, or the requester may not change its style. An API key needs the full 'admin' permission for this.";

    internal static async Task<string?> RefusalAsync(
        OperationGatewayRequest request, HttpContext? context, CancellationToken cancellationToken)
    {
        if (!ApprovedOperationRequester.IsSignedIn(request, context))
        {
            return SignedInRequesterRequired;
        }

        if (ApprovedOperationRequester.HasExchangedToken(context))
        {
            return ApprovedOperationRequester.ExchangedTokenRefused;
        }

        var parameters = ApprovedOperationRequester.ReadParameters(request.Plan?.ExecutionPayload ?? request.ExecutionPayload);
        if (!int.TryParse(parameters?.GetValueOrDefault("storageLayerId"), NumberStyles.None, CultureInfo.InvariantCulture, out var storageLayerId)
            || !await ApprovedOperationRequester.MayAdministerAsync(context.User, context).ConfigureAwait(false))
        {
            return RequesterRefused;
        }

        var layer = await LayerValidationHelpers.ValidateStorageLayerWithAccessV2Async(
            context, storageLayerId, AuthorizationOperation.Admin).ConfigureAwait(false);
        return layer.IsValid && layer.Resource is not null ? null : RequesterRefused;
    }

    internal static bool MatchesStylePlan(EndpointFilterInvocationContext invocation, OperationProposalPlan plan)
        => ApprovedOperationRequester.ReadParameters(plan.ExecutionPayload) is { } approved
            && invocation.Arguments.OfType<LayerStyleUpdateRequest>().SingleOrDefault() is { } received
            && IsSameJson(received.MapLibreStyle, approved.GetValueOrDefault("mapLibreStyle"))
            && IsSameJson(received.DrawingInfo, approved.GetValueOrDefault("drawingInfo"))
            && received.ChangedBy == approved.GetValueOrDefault("changedBy")
            && received.ChangeSummary == approved.GetValueOrDefault("changeSummary");

    internal static bool MatchesSldPlan(EndpointFilterInvocationContext invocation, OperationProposalPlan plan)
        => ApprovedOperationRequester.ReadParameters(plan.ExecutionPayload)?.GetValueOrDefault("body") is { } approved
            && invocation.Arguments.OfType<SldImportBody>().SingleOrDefault()?.Xml == SldImportBody.WithoutByteOrderMark(approved);

    private static bool IsSameJson(JsonElement? received, string? approved)
    {
        var receivedIsNull = received is not { ValueKind: not JsonValueKind.Null };
        if (approved is null || receivedIsNull)
        {
            return receivedIsNull && approved is null or "null";
        }

        using var document = JsonDocument.Parse(approved);
        return JsonElement.DeepEquals(received!.Value, document.RootElement);
    }
}
