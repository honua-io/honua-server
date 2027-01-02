// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.ControlPlane;

// An API key acts for the people who received its key material. Names are not identifiers, so people are
// canonical actor ids, recorded when the key is issued: they outlive the person's account.
internal sealed class ApiKeyPeople(IAdminApiKeyStore? apiKeys)
{
    private static readonly string _builtInAdministrator =
        $"{OidcAuthenticationExtensions.AdminSessionScheme}:subject:-:{ApiKeyAuthenticationHandler.BootstrapAdminActorId:D}";

    public static bool IsKey(string? actorId)
        => OperationProposerApiKeyAuthority.IsBootstrapCredentialActor(actorId)
            || OperationProposerApiKeyAuthority.TryGetKeyId(actorId, out _);

    // Empty when the caller cannot be identified durably.
    public Task<IReadOnlyList<string>> OfCallerAsync(HttpContext context)
        => CanonicalSecurityActor.Resolve(context.User) is { IsDurablyRevalidatable: true } caller
            ? BehindAsync(caller.ActorId, context.RequestAborted)
            : Task.FromResult<IReadOnlyList<string>>([]);

    // The actor itself when it is not an API key; empty when nobody is recorded for the key.
    public async Task<IReadOnlyList<string>> BehindAsync(string? actorId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return [];
        }

        if (OperationProposerApiKeyAuthority.IsBootstrapCredentialActor(actorId))
        {
            return [_builtInAdministrator];
        }

        if (!OperationProposerApiKeyAuthority.TryGetKeyId(actorId, out var keyId))
        {
            return [actorId];
        }

        var key = apiKeys is null ? null : await apiKeys.GetAsync(keyId, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            return [];
        }

        // An approved change runs on a short-lived credential created in the name of the change's requester.
        return key.Permissions.Any(AdminApiKeyPermission.IsApprovedOperationGrant)
            ? await BehindAsync(key.CreatedBy, cancellationToken).ConfigureAwait(false)
            : key.IssuedTo ?? [];
    }
}
