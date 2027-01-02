// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Identity.Abstractions;

namespace Honua.Server.Features.Admin.Services;

internal sealed partial class ManagedUserPrincipalMembershipSource(
    IUserStore userStore,
    ILogger<ManagedUserPrincipalMembershipSource> logger)
    : IPrincipalMembershipSource
{
    public async Task<PrincipalMembership?> ResolveMembershipAsync(
        string principalId,
        CancellationToken cancellationToken = default)
        => await ResolveMembershipAsync(principalId, issuer: null, cancellationToken).ConfigureAwait(false);

    public async Task<PrincipalMembership?> ResolveMembershipAsync(
        string principalId,
        string? issuer,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var user = await userStore.GetUserByPrincipalIdAsync(principalId, issuer, cancellationToken).ConfigureAwait(false);
            return user is null ? null : new PrincipalMembership(user.IsActive, user.IsActive ? user.Roles : []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogMembershipUnavailable(logger, ex);
            throw;
        }
    }

    // Callers refuse access when this fails, so without the line the refusal looks like a decision about the person.
    [LoggerMessage(
        EventId = 9710,
        Level = LogLevel.Warning,
        Message = "The membership store could not be read, so access that depends on it is refused until it answers again.")]
    private static partial void LogMembershipUnavailable(ILogger logger, Exception exception);
}
