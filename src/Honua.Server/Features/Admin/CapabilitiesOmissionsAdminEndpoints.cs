// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Capabilities;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

internal static class CapabilitiesOmissionsAdminEndpoints
{
    public static void MapCapabilitiesOmissionsAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/capabilities")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Capabilities")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/omissions", HandleListOmissionsAsync)
            .WithName("GetCapabilitiesOmissions")
            .WithSummary("List layers currently omitted from capabilities documents")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<ApiResponse<CapabilitiesOmissionsResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> HandleListOmissionsAsync(
        HttpContext context,
        [FromServices] ICapabilitiesOmissionStore omissionStore,
        CancellationToken cancellationToken)
    {
        var parsed = ParseQuery(context.Request.Query);
        if (parsed.Error is not null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "Invalid query parameter",
                parsed.Error);
        }

        var entries = await omissionStore.ListAsync(parsed.Query!, cancellationToken).ConfigureAwait(false);
        var options = context.RequestServices.GetRequiredService<IOptions<CapabilitiesOmissionStoreOptions>>();
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var response = BuildResponse(entries, options.Value, timeProvider.GetUtcNow());

        return Results.Json(
            ApiResponse<CapabilitiesOmissionsResponse>.CreateSuccess(response),
            CapabilitiesOmissionsJsonContext.Default.ApiResponseCapabilitiesOmissionsResponse);
    }

    private static CapabilitiesOmissionsResponse BuildResponse(
        IReadOnlyList<CapabilitiesOmissionEntry> entries,
        CapabilitiesOmissionStoreOptions configured,
        DateTimeOffset generatedAt)
    {
        var ttl = configured.EntryTtl > TimeSpan.Zero
            ? configured.EntryTtl
            : CapabilitiesOmissionStoreOptions.DefaultEntryTtl;

        var items = new CapabilitiesOmissionItem[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            items[i] = new CapabilitiesOmissionItem
            {
                ResourceId = entry.ResourceId,
                Protocol = entry.Protocol,
                Scope = entry.Scope,
                ErrorClass = entry.ErrorClass,
                ObservedAt = entry.ObservedAt,
                ExpiresAt = entry.ExpiresAt,
            };
        }

        return new CapabilitiesOmissionsResponse
        {
            Omissions = items,
            GeneratedAt = generatedAt,
            TtlSeconds = Math.Max(1, (int)Math.Ceiling(ttl.TotalSeconds)),
            MaxEntries = Math.Max(1, configured.MaxEntries),
        };
    }

    private static (CapabilitiesOmissionQuery? Query, string? Error) ParseQuery(IQueryCollection query)
    {
        var limit = CapabilitiesOmissionStoreOptions.DefaultQueryLimit;
        if (query.TryGetValue("limit", out var limitValues)
            && (limitValues.Count != 1
                || !int.TryParse(limitValues[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit < 1
                || limit > CapabilitiesOmissionStoreOptions.MaxQueryLimit))
        {
            return (null, $"'limit' must be an integer between 1 and {CapabilitiesOmissionStoreOptions.MaxQueryLimit}.");
        }

        var protocol = ParseOptionalProtocol(query);
        if (protocol.Error is not null)
        {
            return (null, protocol.Error);
        }

        var scope = ParseOptionalIdentifier(query, "scope");
        if (scope.Error is not null)
        {
            return (null, scope.Error);
        }

        var resourceId = ParseOptionalIdentifier(query, "resourceId");
        return resourceId.Error is not null
            ? (null, resourceId.Error)
            : (new CapabilitiesOmissionQuery
            {
                Protocol = protocol.Value,
                Scope = scope.Value,
                ResourceId = resourceId.Value,
                Limit = limit,
            }, null);
    }

    private static (string? Value, string? Error) ParseOptionalProtocol(IQueryCollection query)
    {
        if (!query.TryGetValue("protocol", out var values))
        {
            return (null, null);
        }

        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            return (null, "'protocol' must be a single non-empty value.");
        }

        try
        {
            return (CapabilitiesOmissionSanitizer.NormalizeProtocol(values[0]!), null);
        }
        catch (ArgumentException)
        {
            return (null, "'protocol' must be a valid protocol identifier.");
        }
    }

    private static (string? Value, string? Error) ParseOptionalIdentifier(IQueryCollection query, string name)
    {
        if (!query.TryGetValue(name, out var values))
        {
            return (null, null);
        }

        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            return (null, $"'{name}' must be a single non-empty value.");
        }

        try
        {
            return (CapabilitiesOmissionSanitizer.NormalizeIdentifier(values[0]!, name), null);
        }
        catch (ArgumentException)
        {
            return (null, $"'{name}' must be at most {CapabilitiesOmissionSanitizer.MaxIdentifierLength} characters without control characters.");
        }
    }
}
