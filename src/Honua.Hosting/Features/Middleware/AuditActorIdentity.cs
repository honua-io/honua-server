// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json.Nodes;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Infrastructure.Security;

namespace Honua.Infrastructure.Middleware;

// The audit actor is the stable, scheme-qualified id. A reviewer also needs the person it names (display name)
// and the identity provider's own subject as issued, so audit details carry both next to it.
internal static class AuditActorIdentity
{
    private static readonly string[] DisplayNameClaimTypes =
        ["name", "preferred_username", "email", ClaimTypes.Name, ClaimTypes.Email];

    public static string? DisplayName(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not { IsAuthenticated: true } identity)
        {
            return null;
        }

        return DisplayNameClaimTypes
            .Select(type => principal.FindFirst(type)?.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?? (string.IsNullOrWhiteSpace(identity.Name) ? null : identity.Name);
    }

    public static string? Subject(ClaimsPrincipal? principal)
        => CanonicalSecurityActor.Resolve(principal) is { } actor ? actor.SubjectId ?? actor.ApiKeyId : null;

    public static void AddTo(JsonObject details, ClaimsPrincipal? principal)
    {
        ArgumentNullException.ThrowIfNull(details);
        AuditEvent.AddDetailIfPresent(details, AuditEvent.ActorNameDetail, DisplayName(principal));
        AuditEvent.AddDetailIfPresent(details, AuditEvent.ActorSubjectDetail, Subject(principal));
    }
}
