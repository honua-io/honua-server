// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Portal.Abstractions;
using Honua.Core.Features.Portal.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.Sharing;

// Community mutations require the owner or an admin and sit behind the same off switch and entitlement as the read surface, so the surface is never silently available.
internal static class SharingCommunityEndpoints
{
    private const string JsonContentType = "application/json";
    private const string AdminRole = "admin";

    public static IEndpointRouteBuilder MapSharingCommunityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost("/sharing/rest/community/createGroup", HandleCreateGroupAsync)
            .WithDisplayName("ArcGIS Portal Create Group")
            .WithName("SharingRestCommunityCreateGroup")
            .WithSummary("Create a community group")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<GroupOperationResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        endpoints.MapGet("/sharing/rest/community/groups/{groupId}", HandleGetGroupAsync)
            .WithDisplayName("ArcGIS Portal Group")
            .WithName("SharingRestCommunityGroup")
            .WithSummary("Fetch a community group. Membership is limited to the owner, members, or an administrator.")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<GroupResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status404NotFound);

        endpoints.MapGet("/sharing/rest/content/groups/{groupId}", HandleGroupContentAsync)
            .WithDisplayName("ArcGIS Portal Group Content")
            .WithName("SharingRestContentGroup")
            .WithSummary("List readable items shared with a group")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<GroupContentResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        endpoints.MapPost("/sharing/rest/community/groups/{groupId}/delete", HandleDeleteGroupAsync)
            .WithDisplayName("ArcGIS Portal Delete Group")
            .WithName("SharingRestCommunityDeleteGroup")
            .WithSummary("Delete a community group")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<GroupOperationResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        endpoints.MapPost("/sharing/rest/community/groups/{groupId}/addUsers", HandleAddUsersAsync)
            .WithDisplayName("ArcGIS Portal Add Group Users")
            .WithName("SharingRestCommunityAddUsers")
            .WithSummary("Add users to a community group")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<GroupMembershipResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        endpoints.MapPost("/sharing/rest/community/groups/{groupId}/removeUsers", HandleRemoveUsersAsync)
            .WithDisplayName("ArcGIS Portal Remove Group Users")
            .WithName("SharingRestCommunityRemoveUsers")
            .WithSummary("Remove users from a community group")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<GroupMembershipResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        endpoints.MapPost("/sharing/rest/content/items/{itemId}/share", HandleShareItemAsync)
            .WithDisplayName("ArcGIS Portal Share Item")
            .WithName("SharingRestContentShareItem")
            .WithSummary("Share a portal item to users, groups, the org, or the public")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<ItemSharingResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        endpoints.MapPost("/sharing/rest/content/items/{itemId}/unshare", HandleUnshareItemAsync)
            .WithDisplayName("ArcGIS Portal Unshare Item")
            .WithName("SharingRestContentUnshareItem")
            .WithSummary("Stop sharing a portal item with groups, the org, or the public")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<ItemSharingResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        return endpoints;
    }

    private static async Task<IResult> HandleCreateGroupAsync(
        HttpContext context,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        var gate = GateSharingSurface(context, logger);
        if (gate is not null)
        {
            return gate;
        }

        var owner = RequireAuthenticatedUser(context);
        if (owner is null)
        {
            return StandardErrorHelpers.CreateUnauthorized(context, "Authentication is required to create a group.");
        }

        if (!PortalResourceReadAuthorizer.TryGetTrustedTenant(context, out _))
        {
            return StandardErrorHelpers.CreateForbidden(context, "A trusted request tenant context is required.");
        }

        if (RequireDurableMutation(context) is { } unsupported)
        {
            return unsupported;
        }

        var form = await ReadFormOrQueryAsync(context).ConfigureAwait(false);
        var title = form.Get("title");
        if (string.IsNullOrWhiteSpace(title))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "title is required.");
        }

        var record = await groupStore.CreateAsync(
            new PortalGroupRegistration(
                Title: title!,
                Description: form.Get("description"),
                Access: form.Get("access") ?? PortalGroupAccess.Private,
                Tags: SplitList(form.Get("tags")),
                TenantId: TenantScopeHelpers.ResolveRequestTenantId(context)),
            owner,
            context.RequestAborted).ConfigureAwait(false);

        var response = new GroupOperationResponse
        {
            Success = true,
            GroupId = record.Id,
            Group = ToGroup(record, includeMembers: true),
        };
        return Results.Json(response, SharingRestJsonContext.Default.GroupOperationResponse, contentType: JsonContentType);
    }

    internal static async Task<IResult> HandleGetGroupAsync(
        HttpContext context,
        string groupId,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        var gate = GateSharingSurface(context, logger);
        if (gate is not null)
        {
            return gate;
        }

        var record = await groupStore.GetAsync(groupId, context.RequestAborted).ConfigureAwait(false);
        if (record is null || !PortalResourceReadAuthorizer.IsGroupTenantVisible(context, record) || !CanSeeGroup(record, context.User))
        {
            // Don't distinguish "not found" from "not visible" so a private group's
            // existence is never leaked to a non-member.
            return StandardErrorHelpers.CreateNotFound(context, "Group does not exist or is inaccessible.");
        }

        return Results.Json(
            ToGroup(record, CanSeeMembers(record, context.User)),
            SharingRestJsonContext.Default.GroupResponse,
            contentType: JsonContentType);
    }

    internal static async Task<IReadOnlyList<GroupResponse>> GetUserGroupsAsync(
        HttpContext context, IPortalGroupStore groupStore, string username, CancellationToken cancellationToken)
    {
        var subject = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var readable = ResolveUsername(context.User);
        var callerMatches = string.Equals(subject, username, StringComparison.OrdinalIgnoreCase)
            || string.Equals(readable, username, StringComparison.OrdinalIgnoreCase);
        if (!PortalResourceReadAuthorizer.TryGetTrustedTenant(context, out _) || !callerMatches)
        {
            return [];
        }

        var groups = await groupStore.ListAsync(cancellationToken).ConfigureAwait(false);
        return groups.Where(group => PortalResourceReadAuthorizer.IsGroupTenantVisible(context, group)
                && (MatchesCaller(group.Owner, username, subject)
                    || group.Members.Any(member => MatchesCaller(member, username, subject))))
            .OrderBy(group => group.Id, StringComparer.Ordinal)
            .Select(group => ToGroup(group, includeMembers: true)).ToArray();
    }

    private static bool MatchesCaller(string candidate, string username, string? subject)
        => string.Equals(candidate, username, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(subject) && string.Equals(candidate, subject, StringComparison.OrdinalIgnoreCase));

    private static async Task<IResult> HandleGroupContentAsync(
        HttpContext context,
        string groupId,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] IPortalItemSharingStore sharingStore,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IPortalItemProjector projector,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        var gate = GateSharingSurface(context, logger);
        if (gate is not null)
        {
            return gate;
        }

        var caller = RequireAuthenticatedUser(context);
        if (caller is null)
        {
            return StandardErrorHelpers.CreateUnauthorized(context, "Authentication is required to list group content.");
        }

        var group = await groupStore.GetAsync(groupId, context.RequestAborted).ConfigureAwait(false);
        // Group content is limited to its owner/members. Public/org visibility of
        // the group description does not authorize reading the content collection.
        if (group is null || !PortalResourceReadAuthorizer.IsGroupTenantVisible(context, group)
            || (!string.Equals(group.Owner, caller, StringComparison.OrdinalIgnoreCase) &&
                !group.Members.Contains(caller, StringComparer.OrdinalIgnoreCase)))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Group does not exist or is inaccessible.");
        }

        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var visible = projector.ProjectVisibleItems(snapshot, context.User, BaseUrlResolver.GetBaseUrl(context));
        var items = new List<PortalItem>();
        foreach (var item in visible.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            var sharing = await sharingStore.GetAsync(item.Id, context.RequestAborted).ConfigureAwait(false);
            if (sharing.GroupIds.Contains(groupId, StringComparer.Ordinal))
            {
                // The existing store has no category assignments. Sharing is
                // additive and never bypasses the projector's underlying RBAC.
                items.Add(item with { GroupCategories = Array.Empty<string>() });
            }
        }

        var (start, num) = SharingRestEndpoints.ResolvePaging(context.Request.Query);
        var skip = start - 1;
        var page = items.Skip(skip).Take(num).ToArray();
        return Results.Json(new GroupContentResponse
        {
            Total = items.Count,
            Start = start,
            Num = page.Length,
            NextStart = (long)skip + page.Length < items.Count ? start + page.Length : -1,
            Items = page,
        }, SharingRestJsonContext.Default.GroupContentResponse, contentType: JsonContentType);
    }

    private static async Task<IResult> HandleDeleteGroupAsync(
        HttpContext context,
        string groupId,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        var gate = GateSharingSurface(context, logger);
        if (gate is not null)
        {
            return gate;
        }

        var caller = RequireAuthenticatedUser(context);
        if (caller is null)
        {
            return StandardErrorHelpers.CreateUnauthorized(context, "Authentication is required to delete a group.");
        }

        if (RequireDurableMutation(context) is { } unsupported)
        {
            return unsupported;
        }

        var record = await groupStore.GetAsync(groupId, context.RequestAborted).ConfigureAwait(false);
        if (record is null || !PortalResourceReadAuthorizer.IsGroupTenantVisible(context, record))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Group does not exist.");
        }

        if (!CanAdministerGroup(record, caller, context.User))
        {
            return StandardErrorHelpers.CreateForbidden(context, "Only the group owner or an administrator may delete the group.");
        }

        await groupStore.DeleteAsync(groupId, context.RequestAborted).ConfigureAwait(false);
        var response = new GroupOperationResponse { Success = true, GroupId = groupId };
        return Results.Json(response, SharingRestJsonContext.Default.GroupOperationResponse, contentType: JsonContentType);
    }

    private static Task<IResult> HandleAddUsersAsync(
        HttpContext context,
        string groupId,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] ILogger<SharingRestLog> logger)
        => MutateMembersAsync(context, groupId, groupStore, logger, add: true);

    private static Task<IResult> HandleRemoveUsersAsync(
        HttpContext context,
        string groupId,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] ILogger<SharingRestLog> logger)
        => MutateMembersAsync(context, groupId, groupStore, logger, add: false);

    private static async Task<IResult> MutateMembersAsync(
        HttpContext context,
        string groupId,
        IPortalGroupStore groupStore,
        ILogger<SharingRestLog> logger,
        bool add)
    {
        var gate = GateSharingSurface(context, logger);
        if (gate is not null)
        {
            return gate;
        }

        var caller = RequireAuthenticatedUser(context);
        if (caller is null)
        {
            return StandardErrorHelpers.CreateUnauthorized(context, "Authentication is required to change group membership.");
        }

        if (RequireDurableMutation(context) is { } unsupported)
        {
            return unsupported;
        }

        var record = await groupStore.GetAsync(groupId, context.RequestAborted).ConfigureAwait(false);
        if (record is null || !PortalResourceReadAuthorizer.IsGroupTenantVisible(context, record))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Group does not exist.");
        }

        if (!CanAdministerGroup(record, caller, context.User))
        {
            return StandardErrorHelpers.CreateForbidden(context, "Only the group owner or an administrator may change membership.");
        }

        var form = await ReadFormOrQueryAsync(context).ConfigureAwait(false);
        var users = SplitList(form.Get("users"));

        var updated = add
            ? await groupStore.AddUsersAsync(groupId, users, context.RequestAborted).ConfigureAwait(false)
            : await groupStore.RemoveUsersAsync(groupId, users, context.RequestAborted).ConfigureAwait(false);

        var response = new GroupMembershipResponse
        {
            Success = true,
            GroupId = groupId,
            Members = updated?.Members ?? [],
        };
        return Results.Json(response, SharingRestJsonContext.Default.GroupMembershipResponse, contentType: JsonContentType);
    }

    private static Task<IResult> HandleShareItemAsync(
        HttpContext context,
        string itemId,
        [FromServices] IPortalItemSharingStore sharingStore,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] ILogger<SharingRestLog> logger)
        => ApplySharingAsync(context, itemId, sharingStore, groupStore, graphProvider, logger, share: true);

    private static Task<IResult> HandleUnshareItemAsync(
        HttpContext context,
        string itemId,
        [FromServices] IPortalItemSharingStore sharingStore,
        [FromServices] IPortalGroupStore groupStore,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] ILogger<SharingRestLog> logger)
        => ApplySharingAsync(context, itemId, sharingStore, groupStore, graphProvider, logger, share: false);

    private static async Task<IResult> ApplySharingAsync(
        HttpContext context,
        string itemId,
        IPortalItemSharingStore sharingStore,
        IPortalGroupStore groupStore,
        IMetadataV2GraphProvider graphProvider,
        ILogger<SharingRestLog> logger,
        bool share)
    {
        var gate = GateSharingSurface(context, logger);
        if (gate is not null)
        {
            return gate;
        }

        var caller = RequireAuthenticatedUser(context);
        if (caller is null)
        {
            return StandardErrorHelpers.CreateUnauthorized(context, "Authentication is required to change item sharing.");
        }

        if (RequireDurableMutation(context) is { } unsupported)
        {
            return unsupported;
        }

        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var service = snapshot.Graph.Services.FirstOrDefault(candidate =>
            string.Equals(candidate.Metadata.Id, itemId, StringComparison.Ordinal));
        if (service is null || !service.IsRoutable()
            || service.PrimaryProtocol is not (ServiceProtocols.FeatureServer or ServiceProtocols.MapServer or ServiceProtocols.ImageServer)
            || !TenantScopeHelpers.IsTenantVisible(context, resource: null, service))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Item does not exist or is inaccessible.");
        }

        // Metadata publisher is the actual owner; first sharing cannot seize ownership.
        if (!IsAdmin(context.User)
            && (string.IsNullOrWhiteSpace(service.Metadata.Publisher)
                || !string.Equals(service.Metadata.Publisher, caller, StringComparison.OrdinalIgnoreCase)))
        {
            return StandardErrorHelpers.CreateForbidden(
                context, "Only the item's publisher or an administrator may change its sharing.");
        }

        var form = await ReadFormOrQueryAsync(context).ConfigureAwait(false);
        var everyone = ParseBool(form.Get("everyone"));
        var org = ParseBool(form.Get("org"));
        var groups = SplitList(form.Get("groups"));

        if (!everyone && !org && groups.Count == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "At least one of everyone, org, or groups must be specified.");
        }

        var notSharedWith = new List<string>(2 + groups.Count);
        if (everyone)
        {
            notSharedWith.Add("everyone");
        }

        if (org)
        {
            notSharedWith.Add("org");
        }

        var existingState = await sharingStore.GetAsync(itemId, context.RequestAborted).ConfigureAwait(false);
        var eligibleGroups = new List<string>();
        foreach (var groupId in groups)
        {
            var group = await groupStore.GetAsync(groupId, context.RequestAborted).ConfigureAwait(false);
            if ((!share && existingState.GroupIds.Contains(groupId, StringComparer.Ordinal))
                || (group is not null && PortalResourceReadAuthorizer.IsGroupTenantVisible(context, group)
                    && (string.Equals(group.Owner, caller, StringComparison.OrdinalIgnoreCase)
                    || group.Members.Contains(caller, StringComparer.OrdinalIgnoreCase))))
            {
                eligibleGroups.Add(groupId);
            }
            else
            {
                notSharedWith.Add(groupId);
            }
        }

        var state = eligibleGroups.Count == 0
            ? existingState
            : share
                ? await sharingStore.ShareAsync(itemId, service.Metadata.Publisher ?? caller,
                    new PortalItemShareRequest(false, false, eligibleGroups), context.RequestAborted).ConfigureAwait(false)
                : await sharingStore.UnshareAsync(itemId,
                    new PortalItemShareRequest(false, false, eligibleGroups), context.RequestAborted).ConfigureAwait(false);
        if (notSharedWith.Count > 0)
        {
            SharingRestLog.ItemSharingNotApplied(logger, itemId, share ? "share" : "unshare");
        }

        var response = new ItemSharingResponse
        {
            ItemId = itemId,
            NotSharedWith = notSharedWith,
            Sharing = new ItemSharingState
            {
                Everyone = false,
                Org = false,
                Groups = state.GroupIds,
            },
        };
        return Results.Json(response, SharingRestJsonContext.Default.ItemSharingResponse, contentType: JsonContentType);
    }

    private static IResult? GateSharingSurface(HttpContext context, ILogger<SharingRestLog> logger)
    {
        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var enabled = configuration.GetValue(SharingRestEndpoints.ReadSurfaceEnabledKey, true);
        if (!enabled || !LicenseGate.IsEntitlementActive(context.RequestServices, SharingRestEndpoints.ReadEntitlementKey))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Portal sharing surface is not available.");
        }

        return null;
    }

    private static IResult? RequireDurableMutation(HttpContext context)
    {
        if (AgentPrincipal.IsAgent(context.User))
        {
            return StandardErrorHelpers.CreateForbidden(
                context, "Agent changes to group membership and item sharing require human approval; ask a person to make this change in the Console.");
        }

        return context.RequestServices.GetService<IPortalAudienceSnapshotProvider>() is null
            ? StandardErrorHelpers.CreateNotImplemented(
                context, "Portal group and item sharing mutations require a durable sharing store.")
            : null;
    }

    private static bool CanSeeGroup(PortalGroupRecord record, ClaimsPrincipal principal)
    {
        if (string.Equals(record.Access, PortalGroupAccess.Public, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (string.Equals(record.Access, PortalGroupAccess.Org, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsOwnerOrMember(record, principal) || IsAdmin(principal);
    }

    private static bool CanSeeMembers(PortalGroupRecord record, ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (IsAdmin(principal))
        {
            return true;
        }

        return IsOwnerOrMember(record, principal);
    }

    private static bool CanAdministerGroup(PortalGroupRecord record, string caller, ClaimsPrincipal principal)
        => string.Equals(record.Owner, caller, StringComparison.OrdinalIgnoreCase)
            || MatchesAnyCallerIdentity(record.Owner, principal)
            || IsAdmin(principal);

    private static bool IsOwnerOrMember(PortalGroupRecord record, ClaimsPrincipal principal)
    {
        foreach (var identity in EnumerateCallerIdentities(principal))
        {
            if (string.Equals(record.Owner, identity, StringComparison.OrdinalIgnoreCase)
                || record.Members.Contains(identity, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAnyCallerIdentity(string? value, ClaimsPrincipal principal)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (var identity in EnumerateCallerIdentities(principal))
        {
            if (string.Equals(value, identity, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> EnumerateCallerIdentities(ClaimsPrincipal principal)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static IEnumerable<string?> Candidates(ClaimsPrincipal user)
        {
            yield return user.FindFirstValue(ClaimTypes.NameIdentifier);
            yield return user.FindFirstValue("sub");
            yield return ServiceDataEditorAuthorization.ResolveReadableLogin(user);
            yield return user.Identity?.Name;
        }

        foreach (var candidate in Candidates(principal))
        {
            if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
            {
                yield return candidate;
            }
        }
    }

    private static bool IsAdmin(ClaimsPrincipal principal)
        => principal.IsInRole(AdminRole) ||
            principal.Claims.Any(c =>
                c.Type == ClaimTypes.Role && string.Equals(c.Value, AdminRole, StringComparison.OrdinalIgnoreCase));

    private static string? RequireAuthenticatedUser(HttpContext context)
    {
        var subject = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return context.User.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(subject)
            ? subject
            : null;
    }

    private static string ResolveUsername(ClaimsPrincipal principal)
        => ServiceDataEditorAuthorization.ResolveReadableLogin(principal)
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub")
            ?? principal.Identity?.Name
            ?? "user";

    private static GroupResponse ToGroup(PortalGroupRecord record, bool includeMembers) => new()
    {
        Id = record.Id,
        Title = record.Title,
        Description = record.Description,
        Owner = record.Owner,
        Access = record.Access,
        Tags = record.Tags,
        Members = includeMembers ? record.Members : null,
        Created = record.Created.ToUnixTimeMilliseconds(),
        Modified = record.Modified.ToUnixTimeMilliseconds(),
    };

    private static List<string> SplitList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool ParseBool(string? raw)
        => string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "1", StringComparison.Ordinal);

    private static async Task<FormOrQuery> ReadFormOrQueryAsync(HttpContext context)
    {
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            return new FormOrQuery(form, null);
        }

        return new FormOrQuery(null, context.Request.Query);
    }

    private readonly struct FormOrQuery(IFormCollection? form, IQueryCollection? query)
    {
        private readonly IFormCollection? _form = form;
        private readonly IQueryCollection? _query = query;

        public string? Get(string key)
        {
            StringValues values = _form is not null ? _form[key] : _query![key];
            var value = values.FirstOrDefault();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }
}
