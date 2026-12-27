// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Licensing;
using Honua.Server.Features.Identity.Scim.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Server.Features.Identity.Scim;

internal static partial class ScimEndpoints
{
    private const string BearerPrefix = "Bearer ";
    private const int MaxPageSize = 200;
    private const int MaxUserNameLength = 256;
    private const int MaxExternalIdLength = 256;
    private const int MaxDisplayNameLength = 512;
    private const int MaxEmailLength = 320;
    private const int MaxGroupDisplayNameLength = 256;
    private const int MaxGroupMemberValueLength = 256;

    internal sealed class ScimEndpointsLog;

    public static void MapScimEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // SCIM provisioning is an Enterprise entitlement (FeatureCatalog
        // .ScimProvisioningKey; ADR-0024 Identity Governance tier, with OIDC
        // multi-provider/claims-mapping). Applied to every /scim/v2 group
        // (Users, Groups, and the RFC 7643 discovery documents) so an unlicensed deployment
        // does not advertise a provisioning surface it cannot serve.
        static ValueTask<object?> RequireScimEntitlement(
            EndpointFilterInvocationContext invocationContext,
            EndpointFilterDelegate next)
        {
            var gate = LicenseGate.RequireEntitlement(
                invocationContext.HttpContext,
                FeatureCatalog.ScimProvisioningKey,
                "SCIM 2.0 provisioning");

            return gate is null
                ? next(invocationContext)
                : ValueTask.FromResult<object?>(gate);
        }

        var users = endpoints.MapGroup("/scim/v2/Users")
            .WithTags("Identity", "SCIM")
            .AllowAnonymous()
            .AddEndpointFilter(RequireScimEntitlement)
            .AddEndpointFilter(RequireScimAuthentication);

        users.MapGet("/", HandleListUsers).WithDisplayName("SCIM List Users");
        users.MapPost("/", HandleCreateUser).WithDisplayName("SCIM Create User");
        users.MapGet("/{id}", HandleGetUser).WithDisplayName("SCIM Get User");
        users.MapPut("/{id}", HandleReplaceUser).WithDisplayName("SCIM Replace User");
        users.MapPatch("/{id}", HandlePatchUser).WithDisplayName("SCIM Patch User");
        users.MapDelete("/{id}", HandleDeleteUser).WithDisplayName("SCIM Delete User");

        var groups = endpoints.MapGroup("/scim/v2/Groups")
            .WithTags("Identity", "SCIM")
            .AllowAnonymous()
            .AddEndpointFilter(RequireScimEntitlement)
            .AddEndpointFilter(RequireScimAuthentication);

        groups.MapGet("/", HandleListGroups).WithDisplayName("SCIM List Groups");
        groups.MapPost("/", HandleCreateGroup).WithDisplayName("SCIM Create Group");
        groups.MapGet("/{id}", HandleGetGroup).WithDisplayName("SCIM Get Group");
        groups.MapPut("/{id}", HandleReplaceGroup).WithDisplayName("SCIM Replace Group");
        groups.MapPatch("/{id}", HandlePatchGroup).WithDisplayName("SCIM Patch Group");
        groups.MapDelete("/{id}", HandleDeleteGroup).WithDisplayName("SCIM Delete Group");

        // RFC 7643 service-provider discovery documents. These let an IdP probe the
        // optional features, resource types, and attribute schemas Honua supports.
        var discovery = endpoints.MapGroup("/scim/v2")
            .WithTags("Identity", "SCIM")
            .AllowAnonymous()
            .AddEndpointFilter(RequireScimEntitlement)
            .AddEndpointFilter(RequireScimAuthentication);

        discovery.MapGet("/ServiceProviderConfig", HandleServiceProviderConfig).WithDisplayName("SCIM ServiceProviderConfig");
        discovery.MapGet("/ResourceTypes", HandleResourceTypes).WithDisplayName("SCIM ResourceTypes");
        discovery.MapGet("/ResourceTypes/{id}", HandleResourceType).WithDisplayName("SCIM ResourceType");
        discovery.MapGet("/Schemas", HandleSchemas).WithDisplayName("SCIM Schemas");
        discovery.MapGet("/Schemas/{id}", HandleSchema).WithDisplayName("SCIM Schema");
    }

    // ---- Users ------------------------------------------------------------------------

    private static async Task<IResult> HandleListUsers(
        HttpContext context,
        [FromServices] IScimUserStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var userName = ParseEqFilter(context.Request.Query["filter"], "userName");
        if (!userName.IsValid)
        {
            return InvalidFilterResult("userName");
        }

        var (startIndex, count) = ReadPaging(context);
        var query = new ScimUserQuery
        {
            UserNameEquals = userName.Value,
            StartIndex = startIndex,
            Count = count,
        };

        var page = await store.ListUsersAsync(query, context.RequestAborted).ConfigureAwait(false);
        var response = new ScimListResponse<ScimUser>
        {
            TotalResults = page.TotalCount,
            StartIndex = startIndex,
            ItemsPerPage = page.Users.Count,
            Resources = page.Users.Select(ToScimUser).ToList(),
        };

        ScimLog.UsersListed(logger, page.Users.Count, page.TotalCount);
        return ScimJson(response, ScimJsonContext.Default.ScimListResponseScimUser, StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandleCreateUser(
        HttpContext context,
        [FromServices] IScimUserStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var input = await ReadUserAsync(context).ConfigureAwait(false);
        if (input is null || string.IsNullOrWhiteSpace(input.UserName))
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "userName is required.", "invalidValue");
        }

        if (string.IsNullOrWhiteSpace(input.ExternalId))
        {
            return ScimErrorResult(
                StatusCodes.Status400BadRequest,
                "externalId is required and must contain the OIDC subject provisioned by this SCIM connection.",
                "invalidValue");
        }

        var email = SelectEmail(input.Emails);
        if (ValidateUserInput(input, email) is { } validationError)
        {
            return validationError;
        }

        var created = await store.CreateUserAsync(
            new ScimUserProvisioning
            {
                UserName = input.UserName.Trim(),
                ExternalId = input.ExternalId.Trim(),
                ExternalIssuer = options.Value.OidcIssuer,
                DisplayName = input.DisplayName,
                Email = email,
                Active = ReadActive(input) is true,
            },
            context.RequestAborted).ConfigureAwait(false);

        if (created is null)
        {
            return ScimErrorResult(StatusCodes.Status409Conflict, "A user with that userName or externalId already exists.", "uniqueness");
        }

        ScimLog.UserProvisioned(logger, created.UserId);
        return ScimJson(ToScimUser(created), ScimJsonContext.Default.ScimUser, StatusCodes.Status201Created);
    }

    private static async Task<IResult> HandleGetUser(
        string id,
        HttpContext context,
        [FromServices] IScimUserStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var user = await store.GetUserAsync(id, context.RequestAborted).ConfigureAwait(false);
        return user is null
            ? ScimErrorResult(StatusCodes.Status404NotFound, "User not found.")
            : ScimJson(ToScimUser(user), ScimJsonContext.Default.ScimUser, StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandleReplaceUser(
        string id,
        HttpContext context,
        [FromServices] IScimUserStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var input = await ReadUserAsync(context).ConfigureAwait(false);
        if (input is null || string.IsNullOrWhiteSpace(input.UserName))
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "userName is required.", "invalidValue");
        }

        var email = SelectEmail(input.Emails);
        if (ValidateUserInput(input, email) is { } validationError)
        {
            return validationError;
        }

        var existing = await store.GetUserAsync(id, context.RequestAborted).ConfigureAwait(false);
        ManagedUser? replaced;
        try
        {
            replaced = await store.ReplaceUserAsync(
                id,
                new ScimUserProvisioning
                {
                    UserName = input.UserName.Trim(),
                    ExternalId = string.IsNullOrWhiteSpace(input.ExternalId) ? null : input.ExternalId.Trim(),
                    ExternalIssuer = options.Value.OidcIssuer,
                    DisplayName = input.DisplayName,
                    Email = email,
                    Active = input.Active.ValueKind == JsonValueKind.Undefined
                        ? existing?.IsActive ?? false
                        : ReadActive(input) is true,
                    // Roles are owned by group membership sync; PUT preserves the current set.
                    Roles = existing?.Roles ?? [],
                },
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The durable store rejects an externalId already owned by another user
            // (unique index); report SCIM uniqueness rather than 500.
            return ScimErrorResult(StatusCodes.Status409Conflict, "Another user already has that externalId.", "uniqueness");
        }

        if (replaced is null)
        {
            return ScimErrorResult(StatusCodes.Status404NotFound, "User not found.");
        }

        await RevokeSessionsIfUserChangedAsync(context, existing, replaced).ConfigureAwait(false);

        ScimLog.UserReplaced(logger, replaced.UserId);
        return ScimJson(ToScimUser(replaced), ScimJsonContext.Default.ScimUser, StatusCodes.Status200OK);
    }

    private static async Task RevokeSessionsIfUserChangedAsync(
        HttpContext context,
        ManagedUser? existing,
        ManagedUser replaced)
    {
        var identityChanged = existing is not null
            && (!string.Equals(existing.ExternalId, replaced.ExternalId, StringComparison.Ordinal)
                || !string.Equals(existing.ExternalIssuer, replaced.ExternalIssuer, StringComparison.Ordinal));
        if (!replaced.IsActive || identityChanged)
        {
            var oauthStore = context.RequestServices.GetService<PortalOAuthStore>();
            await PortalOAuthRefreshRevoker.RevokeManagedUserAsync(
                oauthStore,
                existing,
                context.RequestAborted).ConfigureAwait(false);
            await PortalOAuthRefreshRevoker.RevokeManagedUserAsync(
                oauthStore,
                replaced,
                context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static async Task<IResult> HandlePatchUser(
        string id,
        HttpContext context,
        [FromServices] IScimUserStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var patch = await ReadPatchAsync(context).ConfigureAwait(false);
        if (patch?.Operations is null || patch.Operations.Count == 0)
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "At least one PATCH operation is required.", "invalidValue");
        }

        // The dominant IdP PATCH on a user is toggling "active" for deprovision/reactivate.
        if (ResolveActivePatch(patch.Operations) is not { } active)
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "Unsupported PATCH operation; only the 'active' attribute is patchable.", "invalidValue");
        }

        var updated = await store.SetActiveAsync(id, active, context.RequestAborted).ConfigureAwait(false);
        if (updated is null)
        {
            return ScimErrorResult(StatusCodes.Status404NotFound, "User not found.");
        }

        if (!active)
        {
            await PortalOAuthRefreshRevoker.RevokeManagedUserAsync(
                context.RequestServices.GetService<PortalOAuthStore>(),
                updated,
                context.RequestAborted).ConfigureAwait(false);
        }

        ScimLog.UserActiveChanged(logger, updated.UserId, active);
        return ScimJson(ToScimUser(updated), ScimJsonContext.Default.ScimUser, StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandleDeleteUser(
        string id,
        HttpContext context,
        [FromServices] IScimUserStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var existing = await store.GetUserAsync(id, context.RequestAborted).ConfigureAwait(false);
        var deleted = await store.DeleteUserAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (!deleted)
        {
            return ScimErrorResult(StatusCodes.Status404NotFound, "User not found.");
        }

        await PortalOAuthRefreshRevoker.RevokeManagedUserAsync(
            context.RequestServices.GetService<PortalOAuthStore>(),
            existing,
            context.RequestAborted).ConfigureAwait(false);
        ScimLog.UserDeprovisioned(logger, id);
        return Results.StatusCode(StatusCodes.Status204NoContent);
    }

    // ---- Groups -----------------------------------------------------------------------

    private static async Task<IResult> HandleListGroups(
        HttpContext context,
        [FromServices] IScimGroupStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var displayName = ParseEqFilter(context.Request.Query["filter"], "displayName");
        if (!displayName.IsValid)
        {
            return InvalidFilterResult("displayName");
        }

        var (startIndex, count) = ReadPaging(context);
        var query = new ScimGroupQuery
        {
            DisplayNameEquals = displayName.Value,
            StartIndex = startIndex,
            Count = count,
        };

        var page = await store.ListGroupsAsync(query, context.RequestAborted).ConfigureAwait(false);
        var response = new ScimListResponse<ScimGroupResource>
        {
            TotalResults = page.TotalCount,
            StartIndex = startIndex,
            ItemsPerPage = page.Groups.Count,
            Resources = page.Groups.Select(ToScimGroup).ToList(),
        };

        return ScimJson(response, ScimJsonContext.Default.ScimListResponseScimGroupResource, StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandleCreateGroup(
        HttpContext context,
        [FromServices] IScimGroupStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var input = await ReadGroupAsync(context).ConfigureAwait(false);
        if (input is null || string.IsNullOrWhiteSpace(input.DisplayName))
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "displayName is required.", "invalidValue");
        }

        var displayName = input.DisplayName.Trim();
        if (ValidateGroupInput(displayName, input.Members) is { } validationError)
        {
            return validationError;
        }

        var created = await store.CreateGroupAsync(
            new ScimGroupProvisioning
            {
                DisplayName = displayName,
                MemberUserIds = ExtractMemberIds(input.Members),
            },
            context.RequestAborted).ConfigureAwait(false);

        if (created is null)
        {
            return ScimErrorResult(StatusCodes.Status409Conflict, "A group with that displayName already exists.", "uniqueness");
        }

        ScimLog.GroupProvisioned(logger, created.DisplayName);
        return ScimJson(ToScimGroup(created), ScimJsonContext.Default.ScimGroupResource, StatusCodes.Status201Created);
    }

    private static async Task<IResult> HandleGetGroup(
        string id,
        HttpContext context,
        [FromServices] IScimGroupStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var group = await store.GetGroupAsync(id, context.RequestAborted).ConfigureAwait(false);
        return group is null
            ? ScimErrorResult(StatusCodes.Status404NotFound, "Group not found.")
            : ScimJson(ToScimGroup(group), ScimJsonContext.Default.ScimGroupResource, StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandleReplaceGroup(
        string id,
        HttpContext context,
        [FromServices] IScimGroupStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var input = await ReadGroupAsync(context).ConfigureAwait(false);
        if (input is null || string.IsNullOrWhiteSpace(input.DisplayName))
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "displayName is required.", "invalidValue");
        }

        var displayName = input.DisplayName.Trim();
        if (ValidateGroupInput(displayName, input.Members) is { } validationError)
        {
            return validationError;
        }

        ScimGroup? replaced;
        try
        {
            replaced = await store.ReplaceGroupAsync(
                id,
                new ScimGroupProvisioning
                {
                    DisplayName = displayName,
                    MemberUserIds = ExtractMemberIds(input.Members),
                },
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return ScimErrorResult(StatusCodes.Status409Conflict, "A group with that displayName already exists.", "uniqueness");
        }

        if (replaced is null)
        {
            return ScimErrorResult(StatusCodes.Status404NotFound, "Group not found.");
        }

        ScimLog.GroupReplaced(logger, replaced.DisplayName);
        return ScimJson(ToScimGroup(replaced), ScimJsonContext.Default.ScimGroupResource, StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandlePatchGroup(
        string id,
        HttpContext context,
        [FromServices] IScimGroupStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var patch = await ReadPatchAsync(context).ConfigureAwait(false);
        if (patch?.Operations is null || patch.Operations.Count == 0)
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "At least one PATCH operation is required.", "invalidValue");
        }

        if (ResolveMemberPatch(patch.Operations) is not { } change)
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "Unsupported PATCH operation; only the 'members' attribute is patchable, and each member needs a 'value'.", "invalidValue");
        }

        if (ValidateGroupMembers([.. change.Add, .. change.Remove]) is { } validationError)
        {
            return validationError;
        }

        var updated = await store.UpdateMembersAsync(id, change, context.RequestAborted).ConfigureAwait(false);
        if (updated is null)
        {
            return ScimErrorResult(StatusCodes.Status404NotFound, "Group not found.");
        }

        ScimLog.GroupMembersChanged(logger, updated.DisplayName, change.Add.Count, change.Remove.Count);
        return ScimJson(ToScimGroup(updated), ScimJsonContext.Default.ScimGroupResource, StatusCodes.Status200OK);
    }

    private static async Task<IResult> HandleDeleteGroup(
        string id,
        HttpContext context,
        [FromServices] IScimGroupStore store,
        [FromServices] IOptions<ScimProvisioningOptions> options,
        [FromServices] ILogger<ScimEndpointsLog> logger)
    {
        if (!Authenticate(context, options.Value))
        {
            return Unauthorized();
        }

        var deleted = await store.DeleteGroupAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (!deleted)
        {
            return ScimErrorResult(StatusCodes.Status404NotFound, "Group not found.");
        }

        ScimLog.GroupDeleted(logger, id);
        return Results.StatusCode(StatusCodes.Status204NoContent);
    }

    // ---- Authentication ---------------------------------------------------------------

    private static bool Authenticate(HttpContext context, ScimProvisioningOptions options)
    {
        var configured = options.BearerToken;
        if (string.IsNullOrWhiteSpace(configured))
        {
            // No token configured => SCIM provisioning is disabled; reject everything.
            return false;
        }

        if (!context.Request.Headers.TryGetValue(HeaderNames.Authorization, out var header))
        {
            return false;
        }

        var raw = header.ToString();
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var presented = raw[BearerPrefix.Length..].Trim();
        if (!FixedTimeEquals(presented, configured))
        {
            return false;
        }

        // The static bearer is validated entirely here without attaching a principal to
        // HttpContext.User, so the shared cache policy must be told explicitly or a
        // successful response reads as anonymous and stays cacheable after revocation.
        AuthenticationResponseCachePolicy.MarkAuthenticated(context);
        return true;
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ab.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ab, bb);
    }

    // ---- Mapping ----------------------------------------------------------------------

    private static ScimUser ToScimUser(ManagedUser user) => new()
    {
        Id = user.UserId,
        ExternalId = user.ExternalId,
        UserName = user.UserId,
        DisplayName = user.DisplayName,
        Active = JsonSerializer.SerializeToElement(user.IsActive, ScimJsonContext.Default.Boolean),
        Emails = string.IsNullOrWhiteSpace(user.Email)
            ? null
            : [new ScimEmail { Value = user.Email, Primary = true, Type = "work" }],
        Meta = new ScimMeta
        {
            ResourceType = "User",
            Created = user.CreatedAt,
            LastModified = user.UpdatedAt,
            Location = $"/scim/v2/Users/{user.UserId}",
        },
    };

    private static ScimGroupResource ToScimGroup(ScimGroup group) => new()
    {
        Id = group.GroupId,
        DisplayName = group.DisplayName,
        Members = group.MemberUserIds.Select(m => new ScimMember { Value = m }).ToList(),
        Meta = new ScimMeta
        {
            ResourceType = "Group",
            Created = group.CreatedAt,
            LastModified = group.UpdatedAt,
            Location = $"/scim/v2/Groups/{group.GroupId}",
        },
    };

    private static string? SelectEmail(IReadOnlyList<ScimEmail>? emails)
    {
        if (emails is null || emails.Count == 0)
        {
            return null;
        }

        var primary = emails.FirstOrDefault(e => e is not null && e.Primary == true && !string.IsNullOrWhiteSpace(e.Value));
        return (primary ?? emails.FirstOrDefault(e => e is not null && !string.IsNullOrWhiteSpace(e.Value)))?.Value;
    }

    private static IResult? ValidateUserInput(ScimUser input, string? email)
    {
        var userName = input.UserName?.Trim();
        if (userName is { Length: > MaxUserNameLength })
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest,
                $"userName must be at most {MaxUserNameLength} characters.", "invalidValue");
        }

        if (ReadActive(input) is null)
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "active must be true or false.", "invalidValue");
        }

        if (input.ExternalId?.Trim() is { Length: > MaxExternalIdLength })
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest,
                $"externalId must be at most {MaxExternalIdLength} characters.", "invalidValue");
        }

        var displayName = string.IsNullOrWhiteSpace(input.DisplayName) ? userName : input.DisplayName;
        if (displayName is { Length: > MaxDisplayNameLength })
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest,
                $"displayName must be at most {MaxDisplayNameLength} characters.", "invalidValue");
        }

        if (input.Emails?.Any(static entry => entry is null) == true)
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest, "Each email entry must be an object.", "invalidValue");
        }

        if (email is { Length: > MaxEmailLength })
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest,
                $"email must be at most {MaxEmailLength} characters.", "invalidValue");
        }

        return null;
    }

    private static List<string> ExtractMemberIds(IReadOnlyList<ScimMember?>? members)
        => members is null
            ? []
            : members.Select(static member => member!.Value!.Trim()).ToList();

    private static IResult? ValidateGroupInput(string displayName, IReadOnlyList<ScimMember?>? members)
    {
        if (displayName.Length > MaxGroupDisplayNameLength)
        {
            return ScimErrorResult(StatusCodes.Status400BadRequest,
                $"displayName must be at most {MaxGroupDisplayNameLength} characters.", "invalidValue");
        }

        return members?.Any(static member => string.IsNullOrWhiteSpace(member?.Value)) == true
            ? ScimErrorResult(StatusCodes.Status400BadRequest, "Each member needs a 'value'.", "invalidValue")
            : ValidateGroupMembers(ExtractMemberIds(members));
    }

    private static IResult? ValidateGroupMembers(IReadOnlyList<string> memberIds)
        => memberIds.Any(static memberId => memberId.Length > MaxGroupMemberValueLength)
            ? ScimErrorResult(StatusCodes.Status400BadRequest,
                $"member value must be at most {MaxGroupMemberValueLength} characters.", "invalidValue")
            : null;

    // ---- Patch resolution -------------------------------------------------------------

    private static bool? ResolveActivePatch(IReadOnlyList<ScimPatchOperation> operations)
    {
        bool? active = null;
        foreach (var op in operations)
        {
            if (op is null)
            {
                return null;
            }

            active = ReadActiveOperation(op);
            if (active is null)
            {
                return null;
            }
        }

        return active;
    }

    // Identity providers send either the path "active" with a value, or no path and an object that holds "active".
    private static bool? ReadActiveOperation(ScimPatchOperation op)
    {
        JsonElement? active = NamesAttribute(op.Path, "active")
            ? op.Value
            : string.IsNullOrEmpty(op.Path) && op.Value is { ValueKind: JsonValueKind.Object } attributes
                ? ReadAttribute(attributes, "active")
                : null;
        return op.Op?.Trim().ToLowerInvariant() is "add" or "replace" && active is { } value
            ? ParseBoolean(value)
            : null;
    }

    private static bool? ReadActive(ScimUser input)
        => input.Active.ValueKind == JsonValueKind.Undefined ? true : ParseBoolean(input.Active);

    // Identity providers send a boolean as true or as the text "True".
    private static bool? ParseBoolean(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String when bool.TryParse(element.GetString(), out var parsed) => parsed,
        _ => null,
    };

    private static ScimGroupMemberChange? ResolveMemberPatch(IReadOnlyList<ScimPatchOperation> operations)
    {
        var add = new List<string>();
        var remove = new List<string>();

        foreach (var op in operations)
        {
            if (op is null || ReadMemberOperation(op) is not { } operation)
            {
                return null;
            }

            if (operation.Verb == "add")
            {
                add.AddRange(operation.Ids);
            }
            else
            {
                remove.AddRange(operation.Ids);
            }
        }

        return new ScimGroupMemberChange { Add = add, Remove = remove };
    }

    private static (string Verb, List<string> Ids)? ReadMemberOperation(ScimPatchOperation op)
    {
        var verb = op.Op?.Trim().ToLowerInvariant();
        return verb is "add" or "remove"
            && NamesAttribute(op.Path, "members")
            && op.Value is { } value
            && ReadMemberValues(value) is { } ids
                ? (verb, ids)
                : null;
    }

    private static List<string>? ReadMemberValues(JsonElement value)
    {
        IEnumerable<JsonElement> members = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
        var ids = members.Select(ReadMemberId).ToList();
        return ids.Contains(null) ? null : ids.OfType<string>().ToList();
    }

    private static string? ReadMemberId(JsonElement member)
    {
        var id = member.ValueKind == JsonValueKind.Object && ReadAttribute(member, "value") is { } value ? value : member;
        return id.ValueKind == JsonValueKind.String && id.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;
    }

    // ---- Request parsing & responses --------------------------------------------------

    private static (int StartIndex, int Count) ReadPaging(HttpContext context)
    {
        var startIndex = 1;
        var count = 100;

        if (int.TryParse(context.Request.Query["startIndex"], out var si) && si >= 1)
        {
            startIndex = si;
        }

        if (int.TryParse(context.Request.Query["count"], out var c) && c >= 0)
        {
            count = Math.Min(c, MaxPageSize);
        }

        return (startIndex, count);
    }

    private static async Task<ScimUser?> ReadUserAsync(HttpContext context)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(
                context.Request.Body, ScimJsonContext.Default.ScimUser, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<ScimGroupResource?> ReadGroupAsync(HttpContext context)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(
                context.Request.Body, ScimJsonContext.Default.ScimGroupResource, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<ScimPatchRequest?> ReadPatchAsync(HttpContext context)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(
                context.Request.Body, ScimJsonContext.Default.ScimPatchRequest, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult ScimJson<T>(T body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, int statusCode)
        => Results.Json(body, typeInfo, contentType: ScimSchemas.ContentType, statusCode: statusCode);

    private static IResult Unauthorized()
        => ScimErrorResult(StatusCodes.Status401Unauthorized, "A valid SCIM bearer token is required.");

    private static IResult ScimErrorResult(int statusCode, string detail, string? scimType = null)
        => Results.Json(
            new ScimError
            {
                Status = statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Detail = detail,
                ScimType = scimType,
            },
            ScimJsonContext.Default.ScimError,
            contentType: ScimSchemas.ContentType,
            statusCode: statusCode);
}
