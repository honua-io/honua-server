// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.Infrastructure.Middleware;

// Names who asked for an import on the request, so its saved report and its audit records name the same actor.
internal static class ImportRequestActor
{
    public static ImportRequest StampRequester(ImportRequest request, ClaimsPrincipal user)
    {
        var actor = CanonicalSecurityActor.Resolve(user);
        return request with
        {
            RequestedBy = actor?.ActorId,
            RequestedByType = actor is null ? null : AuditContextResolver.ActorTypeFor(actor.AuthenticationScheme),
            RequestedByName = AuditActorIdentity.DisplayName(user),
            RequestedBySubject = AuditActorIdentity.Subject(user),
        };
    }

    // An agent's approved request runs under the approving person's sign-in, so the agent is named as the
    // requester and that person as the approver.
    public static ImportRequest StampApprovedAgentRequester(ImportRequest request, string agentActorId, ClaimsPrincipal approver)
        => request with
        {
            RequestedBy = agentActorId,
            RequestedByType = AuthenticationExtensions.IsApiKeyActor(agentActorId) ? AuditActorType.ApiKey : AuditActorType.UserId,
            RequestedByName = null,
            RequestedBySubject = null,
            ApprovedBy = CanonicalSecurityActor.Resolve(approver)?.ActorId,
        };
}
