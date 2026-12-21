// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;

namespace Honua.Infrastructure.Authentication;

internal sealed partial class PortalOAuthTokenService
{
    private readonly record struct RefreshExchangeInput(
        PortalOAuthTokenRequest Request,
        PortalOAuthRefreshToken Record,
        string RequestBinding);

    private sealed class RotatedRefreshState
    {
        public required string RawRefreshToken { get; init; }

        public required PortalOAuthRefreshToken Consumed { get; init; }

        public required string RequestBinding { get; init; }

        public PortalOAuthPrincipal? PreValidatedPrincipal { get; init; }
    }

    private sealed class PortalOAuthIssueContext
    {
        public required string ClientId { get; init; }

        public required PortalOAuthPrincipal Principal { get; init; }

        public int? RequestedMinutes { get; init; }

        public required PortalTokenClientType ClientType { get; init; }

        public required string RequestBinding { get; init; }

        public bool IncludeRefreshToken { get; init; }

        public DateTimeOffset? AbsoluteRefreshExpiresAt { get; init; }

        public string? ProviderKey { get; init; }

        public string? IdpRefreshToken { get; init; }
    }

    private async Task<PortalOAuthTokenResult> ExchangeRegisteredClientCredentialsAsync(
        PortalOAuthTokenRequest request,
        CancellationToken cancellationToken)
    {
        var secret = request.ClientSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            return PortalOAuthTokenResult.Failure("invalid_client", "client_secret is required for the client_credentials grant.");
        }

        var client = await _clientStore
            .ValidateSecretAsync(request.ClientId!, secret, cancellationToken)
            .ConfigureAwait(false);
        if (client is null)
        {
            return PortalOAuthTokenResult.Failure("invalid_client", "Client authentication failed.");
        }

        var registeredIp = RequireClientIp(request);
        if (registeredIp is null)
        {
            return PortalOAuthTokenResult.Failure("invalid_request", "Client IP could not be determined for token binding.");
        }

        return await IssueClientCredentialsAsync(client, request.Scope, registeredIp, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PortalOAuthTokenResult> ExchangeNonRotatingRefreshAsync(
        RefreshExchangeInput input,
        CancellationToken cancellationToken)
    {
        var record = input.Record;
        var (refreshedPrincipal, nextIdpRefreshToken, idpFailure) = await ResolveRefreshedPrincipalAsync(
            record, cancellationToken).ConfigureAwait(false);
        if (idpFailure is not null)
        {
            await RemoveRejectedIdpRefreshAsync(input, idpFailure, cancellationToken)
                .ConfigureAwait(false);
            return idpFailure;
        }

        var principal = await RevalidatePrincipalAsync(refreshedPrincipal!, cancellationToken).ConfigureAwait(false);
        if (principal is null)
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "The signed-in identity is no longer active.");
        }

        var refreshedRecord = CloneRefreshWithPrincipal(record, principal, nextIdpRefreshToken);
        if (!await IsNonRotatingRefreshStillLiveAsync(input, refreshedRecord, cancellationToken).ConfigureAwait(false))
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "Refresh token has been revoked.");
        }

        return await IssueAsync(
            BuildNonRotatingIssueContext(input, principal, nextIdpRefreshToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsNonRotatingRefreshStillLiveAsync(
        RefreshExchangeInput input,
        PortalOAuthRefreshToken refreshedRecord,
        CancellationToken cancellationToken)
    {
        if (HasIdpRefreshToken(input.Record))
        {
            if (!await _store.UpdateRefreshTokenAsync(
                    input.Request.RefreshToken!,
                    refreshedRecord,
                    cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        else if (await _store.GetRefreshTokenAsync(input.Request.RefreshToken, cancellationToken).ConfigureAwait(false) is null)
        {
            return false;
        }

        return !await IsRefreshedTokenRevokedAsync(input.Record, refreshedRecord, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PortalOAuthTokenResult> ExchangeRotatingRefreshAsync(
        RefreshExchangeInput input,
        CancellationToken cancellationToken)
    {
        var (preValidatedPrincipal, preCheckFailure) = await PreCheckRotatingRefreshAsync(input.Record, cancellationToken)
            .ConfigureAwait(false);
        if (preCheckFailure is not null)
        {
            return preCheckFailure;
        }

        var consumed = await _store.ConsumeRefreshTokenAsync(input.Request.RefreshToken, cancellationToken).ConfigureAwait(false);
        if (consumed is null)
        {
            return PortalOAuthTokenResult.Failure("invalid_grant", "Refresh token has already been used.");
        }

        var state = new RotatedRefreshState
        {
            RawRefreshToken = input.Request.RefreshToken!,
            Consumed = consumed,
            RequestBinding = input.RequestBinding,
            PreValidatedPrincipal = preValidatedPrincipal,
        };
        var (plan, failure) = await PrepareRotatedIssueAsync(state, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        return await IssueRotatedOrRestoreAsync(plan!, cancellationToken).ConfigureAwait(false);
    }

    private sealed class RotatedIssuePlan
    {
        public required string RawRefreshToken { get; init; }

        public required PortalOAuthRefreshToken Consumed { get; init; }

        public required PortalOAuthIssueContext IssueContext { get; init; }

        public required PortalOAuthRefreshToken RestoreRecord { get; init; }
    }

    private async Task<(PortalOAuthPrincipal? Principal, PortalOAuthTokenResult? Failure)> PreCheckRotatingRefreshAsync(
        PortalOAuthRefreshToken record,
        CancellationToken cancellationToken)
    {
        if (HasIdpRefreshToken(record))
        {
            return IdpRefresher is null
                ? (null, PortalOAuthTokenResult.Failure("invalid_grant", "The identity provider credential cannot be refreshed."))
                : (null, null);
        }

        var principal = await RevalidatePrincipalAsync(record.Principal, cancellationToken).ConfigureAwait(false);
        return principal is null
            ? (null, PortalOAuthTokenResult.Failure("invalid_grant", "The signed-in identity is no longer active."))
            : (principal, null);
    }

    private async Task<PortalOAuthTokenResult> IssueRotatedOrRestoreAsync(
        RotatedIssuePlan plan,
        CancellationToken cancellationToken)
    {
        try
        {
            // Re-check revocation after async IdP/membership calls so a concurrent principal
            // revocation cannot be bypassed by minting a fresh token with IssuedAt > RevokedAt.
            // Keep the lookup inside the restore guard so a transient store-read failure does
            // not permanently consume the already-removed refresh token.
            if (await IsRefreshedTokenRevokedAsync(plan.Consumed, plan.RestoreRecord, cancellationToken).ConfigureAwait(false))
            {
                return PortalOAuthTokenResult.Failure("invalid_grant", "Refresh token has been revoked.");
            }

            return await IssueAsync(plan.IssueContext, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await TryRestoreRefreshTokenAsync(plan.RawRefreshToken, plan.RestoreRecord, cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(RotatedIssuePlan? Plan, PortalOAuthTokenResult? Failure)> PrepareRotatedIssueAsync(
        RotatedRefreshState state,
        CancellationToken cancellationToken)
    {
        var consumed = state.Consumed;
        if (!HasIdpRefreshToken(consumed))
        {
            return (BuildRotatedIssuePlan(state, state.PreValidatedPrincipal!, consumed), null);
        }

        var (refreshedPrincipal, rotatedIdpToken, idpFailure) = await ResolveRefreshedPrincipalAsync(
            consumed, cancellationToken).ConfigureAwait(false);
        if (idpFailure is not null)
        {
            await RestoreIfTransientAsync(state, idpFailure, cancellationToken).ConfigureAwait(false);
            return (null, idpFailure);
        }

        var principal = await RevalidatePrincipalAsync(refreshedPrincipal!, cancellationToken).ConfigureAwait(false);
        if (principal is null)
        {
            return (null, PortalOAuthTokenResult.Failure("invalid_grant", "The signed-in identity is no longer active."));
        }

        var restoreRecord = CloneRefreshWithPrincipal(consumed, principal, rotatedIdpToken);
        return (BuildRotatedIssuePlan(state, principal, restoreRecord), null);
    }

    private static RotatedIssuePlan BuildRotatedIssuePlan(
        RotatedRefreshState state,
        PortalOAuthPrincipal principal,
        PortalOAuthRefreshToken restoreRecord)
        => new()
        {
            RawRefreshToken = state.RawRefreshToken,
            Consumed = state.Consumed,
            IssueContext = BuildRotatedIssueContext(state, principal, restoreRecord.IdpRefreshToken),
            RestoreRecord = restoreRecord,
        };

    private Task RemoveRejectedIdpRefreshAsync(
        RefreshExchangeInput input,
        PortalOAuthTokenResult failure,
        CancellationToken cancellationToken)
        => failure.Error == "invalid_grant" && HasIdpRefreshToken(input.Record)
            ? _store.RemoveRefreshTokenAsync(input.Request.RefreshToken, cancellationToken)
            : Task.CompletedTask;

    private Task RestoreIfTransientAsync(
        RotatedRefreshState state,
        PortalOAuthTokenResult failure,
        CancellationToken cancellationToken)
        => failure.Error == "temporarily_unavailable"
            ? TryRestoreRefreshTokenAsync(state.RawRefreshToken, state.Consumed, cancellationToken)
            : Task.CompletedTask;

    private static PortalOAuthIssueContext BuildNonRotatingIssueContext(
        RefreshExchangeInput input,
        PortalOAuthPrincipal principal,
        string? nextIdpRefreshToken)
        => new()
        {
            ClientId = input.Record.ClientId,
            Principal = principal,
            ClientType = input.Record.ClientType ?? PortalTokenClientType.Referer,
            RequestBinding = input.Record.BindingValue ?? input.RequestBinding,
            IncludeRefreshToken = false,
            AbsoluteRefreshExpiresAt = input.Record.ExpiresAt,
            ProviderKey = input.Record.ProviderKey,
            IdpRefreshToken = nextIdpRefreshToken,
        };

    private static PortalOAuthIssueContext BuildRotatedIssueContext(
        RotatedRefreshState state,
        PortalOAuthPrincipal principal,
        string? nextIdpRefreshToken)
        => new()
        {
            ClientId = state.Consumed.ClientId,
            Principal = principal,
            ClientType = state.Consumed.ClientType ?? PortalTokenClientType.Referer,
            RequestBinding = state.Consumed.BindingValue ?? state.RequestBinding,
            IncludeRefreshToken = true,
            AbsoluteRefreshExpiresAt = state.Consumed.ExpiresAt,
            ProviderKey = state.Consumed.ProviderKey,
            IdpRefreshToken = nextIdpRefreshToken,
        };

    private static PortalOAuthRefreshToken CloneRefreshWithPrincipal(
        PortalOAuthRefreshToken source,
        PortalOAuthPrincipal principal,
        string? idpRefreshToken)
        => new()
        {
            ClientType = source.ClientType,
            BindingValue = source.BindingValue,
            ClientId = source.ClientId,
            Principal = principal,
            IssuedAt = source.IssuedAt,
            ExpiresAt = source.ExpiresAt,
            ProviderKey = source.ProviderKey,
            IdpRefreshToken = idpRefreshToken,
        };

    private async Task TryRestoreRefreshTokenAsync(
        string refreshToken,
        PortalOAuthRefreshToken record,
        CancellationToken cancellationToken)
    {
        try
        {
            await _store.RestoreRefreshTokenAsync(refreshToken, record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Best-effort restore so the client can retry after a transient failure.
        }
    }

    private async Task<bool> IsRefreshedTokenRevokedAsync(
        PortalOAuthRefreshToken original,
        PortalOAuthRefreshToken refreshed,
        CancellationToken cancellationToken)
        => await IsRefreshRevokedAsync(original, cancellationToken).ConfigureAwait(false)
            || (!string.Equals(refreshed.Principal.Source?.Reference, original.Principal.Source?.Reference, StringComparison.Ordinal)
                && await IsRefreshRevokedAsync(refreshed, cancellationToken).ConfigureAwait(false));

    private static bool HasIdpRefreshToken(PortalOAuthRefreshToken record)
        => !string.IsNullOrWhiteSpace(record.IdpRefreshToken)
            && !string.IsNullOrWhiteSpace(record.ProviderKey);

    private async Task<(PortalOAuthPrincipal? Principal, string? NextIdpRefreshToken, PortalOAuthTokenResult? Failure)>
        ResolveRefreshedPrincipalAsync(
            PortalOAuthRefreshToken record,
            CancellationToken cancellationToken)
    {
        if (!HasIdpRefreshToken(record))
        {
            return (record.Principal, null, null);
        }

        if (IdpRefresher is null)
        {
            return (null, null, PortalOAuthTokenResult.Failure(
                "invalid_grant", "The identity provider credential cannot be refreshed."));
        }

        var refreshResult = await IdpRefresher.RefreshAsync(
            new PortalOAuthIdpRefreshRequest(record.ProviderKey!, record.IdpRefreshToken!, record.Principal),
            cancellationToken).ConfigureAwait(false);
        if (refreshResult.Status == PortalOAuthIdpRefreshStatus.Succeeded && refreshResult.Principal is not null)
        {
            return (refreshResult.Principal, refreshResult.IdpRefreshToken ?? record.IdpRefreshToken, null);
        }

        return (null, null, PortalOAuthTokenResult.Failure(
            refreshResult.Error ?? "invalid_grant",
            refreshResult.ErrorDescription ?? "The identity provider credential is no longer valid."));
    }
}
