// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class AdminDiscoveryMetadataEndpoints
{
    private const int MaxTitleLength = 512;
    private const int MaxDescriptionLength = 16384;
    private const int MaxKeywordLength = 256;
    private const int MaxKeywords = 100;

    public static void MapAdminDiscoveryMetadataEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin")
            .WithApiVersionSet().HasApiVersion(1, 0)
            .WithTags("Admin", "Metadata").RequireAdminAuthorization();
        group.MapGet("/metadata/layers/{storageLayerId:int}/discovery", GetLayerAsync)
            .WithName("GetAdminLayerDiscovery");
        group.MapPut("/metadata/layers/{storageLayerId:int}/discovery", UpdateLayerAsync)
            .WithName("UpdateAdminLayerDiscovery");
        group.MapGet("/metadata/layers/{storageLayerId:int}/history", GetLayerHistoryAsync)
            .WithName("GetAdminLayerMetadataHistory");
        group.MapGet("/services/{serviceName}/discovery", GetServiceAsync)
            .WithName("GetAdminServiceDiscovery");
        group.MapPut("/services/{serviceName}/discovery", UpdateServiceAsync)
            .WithName("UpdateAdminServiceDiscovery");
        group.MapGet("/services/{serviceName}/history", GetServiceHistoryAsync)
            .WithName("GetAdminServiceMetadataHistory");
    }

    private static Task<IResult> GetLayerAsync(int storageLayerId, HttpContext context,
        [FromServices] IMetadataV2GraphProvider provider) =>
        ReadAsync(context, provider, snapshot => DiscoveryMetadataTarget.ForLayer(snapshot, storageLayerId));

    private static Task<IResult> GetServiceAsync(string serviceName, HttpContext context,
        [FromServices] IMetadataV2GraphProvider provider) =>
        ReadAsync(context, provider, snapshot => DiscoveryMetadataTarget.ForService(snapshot, serviceName));

    private static Task<IResult> GetLayerHistoryAsync(int storageLayerId, int? limit, HttpContext context) =>
        ReadHistoryAsync(context, limit ?? 50, snapshot => DiscoveryMetadataTarget.ForLayer(snapshot, storageLayerId));

    private static Task<IResult> GetServiceHistoryAsync(string serviceName, int? limit, HttpContext context) =>
        ReadHistoryAsync(context, limit ?? 50, snapshot => DiscoveryMetadataTarget.ForService(snapshot, serviceName));

    private static Task<IResult> UpdateLayerAsync(int storageLayerId, DiscoveryMetadataUpdateRequest request, HttpContext context) =>
        WriteAsync(context, new DiscoveryWriteTarget(
            request,
            snapshot => DiscoveryMetadataTarget.ForLayer(snapshot, storageLayerId),
            "admin.layer.discovery.set",
            "storageLayerId",
            storageLayerId.ToString(CultureInfo.InvariantCulture)));

    private static Task<IResult> UpdateServiceAsync(string serviceName, DiscoveryMetadataUpdateRequest request, HttpContext context) =>
        WriteAsync(context, new DiscoveryWriteTarget(
            request,
            snapshot => DiscoveryMetadataTarget.ForService(snapshot, serviceName),
            "admin.services.discovery.set",
            "serviceName",
            serviceName));

    private static async Task<IResult> ReadAsync(HttpContext context, IMetadataV2GraphProvider provider,
        Func<MetadataV2GraphSnapshot, ResourceValidationResult<DiscoveryMetadataTarget>> resolve)
    {
        var snapshot = await provider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var target = resolve(snapshot);
        return target.IsValid
            ? Respond(snapshot, target.Resource!)
            : ServiceResourceValidationHelpers.CreateAdminValidationProblem(context, target, "Metadata target not found.");
    }

    private static async Task<IResult> ReadHistoryAsync(HttpContext context, int limit,
        Func<MetadataV2GraphSnapshot, ResourceValidationResult<DiscoveryMetadataTarget>> resolve)
    {
        var provider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await provider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var target = resolve(snapshot);
        if (!target.IsValid)
            return ServiceResourceValidationHelpers.CreateAdminValidationProblem(context, target, "Metadata target not found.");

        var reader = context.RequestServices.GetService<IMetadataFieldHistoryReader>();
        var entries = reader is null
            ? []
            : await reader.GetItemHistoryAsync(
                new MetadataFieldHistoryQuery(target.Resource!.HistoryItemKind, target.Resource.Metadata.Id, limit),
                context.RequestAborted).ConfigureAwait(false);
        var payload = new MetadataFieldHistoryResponse
        {
            EntityId = target.Resource!.Metadata.Id,
            ItemKind = target.Resource.HistoryItemKind,
            Entries = entries.Select(ToHistoryItem).ToArray()
        };
        return Results.Json(ApiResponse<MetadataFieldHistoryResponse>.CreateSuccess(payload),
            DiscoveryMetadataJsonContext.Default.ApiResponseMetadataFieldHistoryResponse);
    }

    private static async Task<IResult> WriteAsync(HttpContext context, DiscoveryWriteTarget write)
    {
        var error = Validate(write.Request);
        if (error is not null)
            return Problem(context, 400, error);
        var store = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var snapshot = await store.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var target = write.Resolve(snapshot);
        if (!target.IsValid)
            return ServiceResourceValidationHelpers.CreateAdminValidationProblem(context, target, "Metadata target not found.");
        if (!string.Equals(snapshot.Etag, write.Request.Etag, StringComparison.Ordinal))
            return Problem(context, 409, "Metadata changed. Reload before saving.");

        var customErrors = ValidateCustomFields(snapshot.Graph.CustomFieldSchemas, target.Resource!, write.Request);
        if (customErrors.Count > 0)
            return Problem(context, 400, string.Join(" ", customErrors));

        if (RequiresApiKeyProposal(context))
            return await SubmitProposalAsync(context, write).ConfigureAwait(false);

        MetadataV2GraphSnapshot saved;
        try
        {
            saved = await store.SaveAsync(target.Resource!.Apply(snapshot.Graph, write.Request),
                snapshot.Etag, context.RequestAborted).ConfigureAwait(false);
        }
        catch (MetadataV2GraphConcurrencyException)
        {
            return Problem(context, 409, "Metadata changed. Reload before saving.");
        }
        var cache = context.RequestServices.GetRequiredService<OutputCacheInvalidationService>();
        await cache.InvalidateServiceCatalogAsync(null, null, context.RequestAborted).ConfigureAwait(false);
        return Respond(saved, write.Resolve(saved).Resource!);
    }

    private static bool RequiresApiKeyProposal(HttpContext context)
        => Guid.TryParse(context.User.FindFirst("api_key_id")?.Value, out var keyId)
            && keyId != Guid.Empty
            && !context.User.IsInRole(AdminApiKeyPermission.ApprovedOperationRole)
            && context.Features.Get<AttestedOperationLineage>() is null;

    private static async Task<IResult> SubmitProposalAsync(HttpContext context, DiscoveryWriteTarget write)
    {
        var invoker = context.RequestServices.GetService<IOperationInvoker>();
        if (invoker is null)
            return Problem(context, 403, AgentApprovalRule.Reason);

        var parameters = BuildProposalParameters(write);
        var roles = AgentPrincipal.EffectiveRoles(context.User)
            .Append(AgentApprovalRule.AgentRole)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var handle = await invoker.SubmitAsync(
            new OperationRequest
            {
                OperationId = write.OperationId,
                ServiceName = write.RouteParameterName == "serviceName" ? write.RouteParameterValue : null,
                Parameters = parameters
            },
            new OperationPolicyContext
            {
                PrincipalId = CanonicalSecurityActor.Resolve(context.User)?.ActorId,
                TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
                SchemaName = context.RequestServices.GetService<ISchemaContext>()?.CurrentSchema,
                AuthorizationOutcome = "authorized",
                Tier = context.RequestServices.GetService<ILicenseEntitlementService>()?.GetSnapshot().Edition.ToString().ToLowerInvariant(),
                Roles = roles,
                ScopeGoverned = OperatorScopeCatalog.IsScopeGoverned(context.User),
                RecognizedScopes = OperatorScopeCatalog.CollectRecognizedScopes(context.User).Order(StringComparer.Ordinal).ToArray(),
            },
            context.RequestAborted).ConfigureAwait(false);

        if (handle.Status == OperationHandleStatus.RequiresApproval && !string.IsNullOrWhiteSpace(handle.ProposalId))
        {
            return Results.Json(
                ApiResponse<MetadataProposalAcceptedResponse>.CreateSuccess(new MetadataProposalAcceptedResponse
                {
                    ProposalId = handle.ProposalId,
                    OperationId = write.OperationId,
                    Status = "AwaitingApproval",
                    Message = "Metadata change submitted as a proposal for one human approval."
                }),
                DiscoveryMetadataJsonContext.Default.ApiResponseMetadataProposalAcceptedResponse,
                statusCode: StatusCodes.Status202Accepted);
        }

        return Problem(context, 403, handle.Result?.Summary ?? AgentApprovalRule.Reason);
    }

    private static Dictionary<string, string?> BuildProposalParameters(DiscoveryWriteTarget write)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [write.RouteParameterName] = write.RouteParameterValue,
            ["etag"] = write.Request.Etag,
            ["keywords"] = JsonSerializer.Serialize(write.Request.Keywords, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest.Options)
        };
        if (write.Request.Title is not null)
            parameters["title"] = write.Request.Title;
        if (write.Request.Description is not null)
            parameters["description"] = write.Request.Description;
        if (write.Request.CustomFields is not null)
            parameters["customFields"] = JsonSerializer.Serialize(write.Request.CustomFields, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest.Options);
        return parameters;
    }

    private static IReadOnlyList<string> ValidateCustomFields(
        IReadOnlyList<MetadataV2CustomFieldDefinition> schemas,
        DiscoveryMetadataTarget target,
        DiscoveryMetadataUpdateRequest request)
    {
        if (schemas.Count == 0 && request.CustomFields is null or { Count: 0 })
            return [];
        var effectiveValues = request.CustomFields ?? target.Metadata.CustomFields;
        return MetadataV2CustomFieldValidator.ValidateEditValues(target.ItemKind, schemas, effectiveValues);
    }

    private static MetadataFieldHistoryItemResponse ToHistoryItem(MetadataFieldHistoryEntry entry) => new()
    {
        Id = entry.Id,
        Revision = entry.Revision,
        ItemKind = entry.ItemKind,
        ItemId = entry.ItemId,
        FieldPath = entry.FieldPath,
        OldValue = ParseOptionalJson(entry.OldValueJson),
        NewValue = ParseOptionalJson(entry.NewValueJson),
        Actor = entry.Actor,
        ChangedAt = entry.ChangedAt
    };

    private static JsonElement? ParseOptionalJson(string? raw)
    {
        if (raw is null)
            return null;
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static string? Validate(DiscoveryMetadataUpdateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Etag))
            return "An ETag from the discovery read is required.";
        if (!ValidText(request.Title, MaxTitleLength) || !ValidText(request.Description, MaxDescriptionLength))
            return "Title and description must be within their length limits and contain no invalid control characters.";
        if (request.Keywords is null || request.Keywords.Length > MaxKeywords ||
            request.Keywords.Any(keyword => string.IsNullOrWhiteSpace(keyword) || !ValidText(keyword, MaxKeywordLength)))
            return "Supply at most 100 nonempty keywords of at most 256 characters each.";
        return null;
    }

    private static bool ValidText(string? value, int limit) => value is null ||
        (value.Length <= limit && !value.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')));

    private static IResult Respond(MetadataV2GraphSnapshot snapshot, DiscoveryMetadataTarget target) =>
        Results.Json(ApiResponse<DiscoveryMetadataResponse>.CreateSuccess(new()
        {
            Etag = snapshot.Etag,
            EntityId = target.Metadata.Id,
            Title = target.Metadata.Title,
            Description = target.Metadata.Description,
            Keywords = target.Metadata.Keywords,
            AffectedPublications = target.Publications,
            CustomFields = target.Metadata.CustomFields,
            CustomFieldSchema = snapshot.Graph.CustomFieldSchemas
                .Where(field => field.AppliesTo(target.ItemKind))
                .ToArray()
        }), DiscoveryMetadataJsonContext.Default.ApiResponseDiscoveryMetadataResponse);

    private static IResult Problem(HttpContext context, int status, string detail) =>
        ProblemDetailsHelpers.CreateAdminProblem(context, status, detail);

    private sealed record DiscoveryWriteTarget(
        DiscoveryMetadataUpdateRequest Request,
        Func<MetadataV2GraphSnapshot, ResourceValidationResult<DiscoveryMetadataTarget>> Resolve,
        string OperationId,
        string RouteParameterName,
        string RouteParameterValue);
}
