// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Console;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Features.Operations;

internal static partial class AdminOperationCurrentSettingsReader
{
    private static readonly TimeSpan SessionLoopbackCredentialLifetime = TimeSpan.FromMinutes(1);

    private static async Task<Dictionary<string, string?>?> FetchCurrentValuesAsync(
        CurrentSettingsFetch fetch,
        CancellationToken cancellationToken)
    {
        using var message = CreateGetMessage(BuildLoopbackUri(fetch), fetch.Context);
        (IAdminApiKeyStore Store, Guid CredentialId)? minted = null;

        try
        {
            if (!RequestCredentialCatalog.HasExplicitCredential(fetch.Context.Request) && HasBrowserSessionCookie(fetch.Context))
            {
                minted = await TryAttachSessionLoopbackCredentialAsync(message, fetch, cancellationToken).ConfigureAwait(false);
                if (minted is null)
                {
                    return null;
                }
            }

            return await SendCurrentSettingsGetAsync(message, fetch.HttpClientFactory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (minted is not null)
            {
                await RevokeSessionLoopbackCredentialAsync(minted.Value.Store, minted.Value.CredentialId, fetch)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task<Dictionary<string, string?>?> SendCurrentSettingsGetAsync(
        HttpRequestMessage message,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await httpClientFactory
                .CreateClient(AdminApiOperationExecutor.HttpClientName)
                .SendAsync(message, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseCurrentObject(body);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static Uri BuildLoopbackUri(CurrentSettingsFetch fetch)
    {
        var scheme = fetch.Context.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() is null
            ? Uri.UriSchemeHttp
            : Uri.UriSchemeHttps;
        return new UriBuilder(
            scheme,
            IPAddress.Loopback.ToString(),
            fetch.Context.Connection.LocalPort,
            "/api/v1/admin" + fetch.RelativePath).Uri;
    }

    private static async Task<(IAdminApiKeyStore Store, Guid CredentialId)?> TryAttachSessionLoopbackCredentialAsync(
        HttpRequestMessage message,
        CurrentSettingsFetch fetch,
        CancellationToken cancellationToken)
    {
        var receivedPath = AdminApiKeyPermission.ReceivedPath(message.RequestUri!.AbsolutePath);
        if (!AdminApiKeyPermission.IsAuthorized(fetch.Context.User, HttpMethod.Get.Method, receivedPath)
            || fetch.Context.RequestServices.GetService<IAdminApiKeyStore>() is not { } apiKeyStore)
        {
            return null;
        }

        var clock = fetch.Context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var tenantId = fetch.Proposal.TenantId
            ?? fetch.Context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var createdBy = ConsolePrincipal.ResolveActorId(fetch.Context.User);
        AdminApiKeyCreateResult issued;
        try
        {
            issued = await apiKeyStore.CreateAsync(
                $"proposal-review:{fetch.Proposal.ProposalId}",
                AdminApiKeyPermission.CreateApprovedOperationGrants(HttpMethod.Get.Method, receivedPath, tenantId),
                clock.GetUtcNow().Add(SessionLoopbackCredentialLifetime),
                createdBy,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogCredentialIssueFailed(CreateLogger(fetch.Context), fetch.Proposal.ProposalId, ex);
            return null;
        }

        message.Headers.TryAddWithoutValidation("X-API-Key", issued.Key);
        ReplaceTenantHeader(message, tenantId);
        return (apiKeyStore, issued.Record.Id);
    }

    private static void ReplaceTenantHeader(HttpRequestMessage message, string? tenantId)
    {
        message.Headers.Remove("X-Honua-Tenant");
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            message.Headers.TryAddWithoutValidation("X-Honua-Tenant", tenantId);
        }
    }

    // The key opens one GET path and expires within a minute, so the values already read are still shown.
    private static async Task RevokeSessionLoopbackCredentialAsync(
        IAdminApiKeyStore store,
        Guid credentialId,
        CurrentSettingsFetch fetch)
    {
        try
        {
            await ApprovedOperationCredentialRevocation.RevokeAsync(store, credentialId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCredentialRevocationFailed(CreateLogger(fetch.Context), fetch.Proposal.ProposalId, ex);
        }
    }

    private static ILogger CreateLogger(HttpContext context)
        => context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(AdminOperationCurrentSettingsReader))
            ?? NullLogger.Instance;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not issue the credential that reads the current settings for proposal {ProposalId}")]
    private static partial void LogCredentialIssueFailed(ILogger logger, string proposalId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not revoke the credential that read the current settings for proposal {ProposalId}")]
    private static partial void LogCredentialRevocationFailed(ILogger logger, string proposalId, Exception exception);

    private static bool HasBrowserSessionCookie(HttpContext context)
        => context.Request.Cookies.TryGetValue(AdminAuthSessionStore.AuthSessionCookieName, out var sessionId)
           && !string.IsNullOrWhiteSpace(sessionId);

    private static HttpRequestMessage CreateGetMessage(Uri uri, HttpContext context)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.Host = context.Request.Host.Value;
        AdminOperationLoopbackTls.PinServedCertificate(message, context);
        if (context.Request.Headers.Authorization is { Count: > 0 } authorization)
        {
            message.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization.ToString());
        }

        CopyHeader(context, message, "X-API-Key");
        CopyHeader(context, message, "X-Honua-Tenant");
        CopyHeader(context, message, "X-Honua-Test-Schema");
        return message;
    }

    private static void CopyHeader(HttpContext source, HttpRequestMessage destination, string name)
    {
        if (source.Request.Headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
        {
            destination.Headers.TryAddWithoutValidation(name, value.ToString());
        }
    }
}
