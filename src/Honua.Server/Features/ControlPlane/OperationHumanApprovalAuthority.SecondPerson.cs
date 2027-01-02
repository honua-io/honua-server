// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.ControlPlane;

internal sealed partial class OperationHumanApprovalAuthority
{
    internal const string AllowSelfApprovalKey = "Operations:Approval:AllowSelfApproval";

    private async Task<bool> ResolveApproverIsRequesterAsync(
        string? requestedBy, string approverActorId, CancellationToken cancellationToken)
    {
        var approverIsRequester = IsSameActor(requestedBy, approverActorId);
        if (IsSelfApprovalAllowed())
        {
            return approverIsRequester;
        }

        if (approverIsRequester)
        {
            throw new SecondApproverRequiredException(SecondApproverRequiredException.ApproverRequested);
        }

        await RefuseKeyRecipientAsync(requestedBy, approverActorId, cancellationToken).ConfigureAwait(false);
        return false;
    }

    // Two-person control would be one person if the holder of the requesting API key could also approve.
    private async Task RefuseKeyRecipientAsync(
        string? requestedBy, string approverActorId, CancellationToken cancellationToken)
    {
        if (!ApiKeyPeople.IsKey(requestedBy))
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var people = await new ApiKeyPeople(scope.ServiceProvider.GetService<IAdminApiKeyStore>())
            .BehindAsync(requestedBy, cancellationToken).ConfigureAwait(false);
        if (people.Count == 0)
        {
            throw new SecondApproverRequiredException(SecondApproverRequiredException.KeyRecipientUnknown);
        }

        if (people.Any(person => IsSameActor(person, approverActorId)))
        {
            throw new SecondApproverRequiredException(SecondApproverRequiredException.ApproverHoldsKey);
        }
    }

    // The rule is one human yes, so a person may approve what they requested; two-person control is an operator opt-in.
    private bool IsSelfApprovalAllowed()
    {
        var configured = configuration[AllowSelfApprovalKey];
        return string.IsNullOrWhiteSpace(configured) || (bool.TryParse(configured, out var allowed) && allowed);
    }

    private static bool IsSameActor(string? requestedBy, string approverActorId)
    {
        if (string.IsNullOrWhiteSpace(requestedBy))
        {
            return false;
        }

        if (string.Equals(requestedBy, approverActorId, StringComparison.Ordinal))
        {
            return true;
        }

        var requestedKey = CanonicalSecurityActor.ResolveIdentityKey(requestedBy);
        var approverKey = CanonicalSecurityActor.ResolveIdentityKey(approverActorId);
        return requestedKey is not null && string.Equals(requestedKey, approverKey, StringComparison.Ordinal);
    }
}

internal sealed class SecondApproverRequiredException(string reason) : HumanApprovalRequiredException(Rule + reason)
{
    internal const string ApproverRequested =
        "you requested this one, so another approver must approve it in Console.";

    internal const string ApproverHoldsKey =
        "this one was requested with an API key that you created or rotated, so another approver must approve it in Console.";

    internal const string KeyRecipientUnknown =
        "this one was requested with an API key, and the server has no record of who received that key. "
        + "Create a new key in Console and request the change again with it.";

    private const string Rule = "This server requires a second person to approve changes: ";
}
