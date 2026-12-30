// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Console;

namespace Honua.Server.Features.Operations;

// Reads the live resource behind a paired admin *.get/*.set operation so proposal review shows current beside new values.
internal static class AdminOperationCurrentSettingsReader
{
    private static readonly TimeSpan SessionLoopbackCredentialLifetime = TimeSpan.FromMinutes(1);

    private sealed record EnrichmentTarget(
        AdminApiOperationCatalog.Definition GetDefinition,
        OperationDescriptor SetDescriptor,
        OperationRequest Request,
        string BoundPath,
        IHttpClientFactory HttpClientFactory);

    private sealed record CurrentSettingsFetch(
        IHttpClientFactory HttpClientFactory,
        HttpContext Context,
        OperationProposal Proposal,
        string RelativePath);

    private static readonly string[] StoredDiffHeaderPrefixes =
        ["Mode: ", "Target operation: ", "Tenant: ", "connectionId: ", "serviceName: ", "field: "];

    public static async Task<IReadOnlyList<string>> EnrichDiffAsync(
        OperationProposal proposal,
        IReadOnlyList<string> storedDiff,
        HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(storedDiff);
        ArgumentNullException.ThrowIfNull(context);

        if (ResolveTarget(proposal, context) is not { } target)
        {
            return storedDiff;
        }

        var currentValues = await FetchCurrentValuesAsync(
                new CurrentSettingsFetch(target.HttpClientFactory, context, proposal, target.BoundPath),
                context.RequestAborted)
            .ConfigureAwait(false);

        var headerLines = ExtractHeaderLines(storedDiff);
        var settingsRequest = StripRouteTokens(target.Request, target.GetDefinition.Path);
        var changeContext = currentValues is not null
            ? new AdminOperationChangeContext { CurrentValues = currentValues }
            : new AdminOperationChangeContext { CurrentValuesUnavailable = true };
        var comparisonLines = AdminOperationChangeComparison.BuildLines(
            new AdminOperationChangeComparisonRequest
            {
                Descriptor = target.SetDescriptor,
                Request = settingsRequest,
                Context = changeContext,
                FormatValue = AdminOperationReview.DisplayValue,
            });
        return [.. headerLines, .. comparisonLines];
    }

    private static EnrichmentTarget? ResolveTarget(OperationProposal proposal, HttpContext context)
    {
        if (proposal.Status is not (OperationProposalStatus.Planned or OperationProposalStatus.AwaitingApproval)
            || proposal.OperationId is not { } operationId
            || FindPairedGet(operationId) is not { } getDefinition
            || FindDescriptor(operationId) is not { } setDescriptor
            || context.Connection.LocalPort <= 0
            || context.RequestServices.GetService<IHttpClientFactory>() is not { } httpClientFactory
            || ReadPayload(proposal.Plan.ExecutionPayload) is not { } payload)
        {
            return null;
        }

        var request = payload.ToOperationRequest();
        return BindPath(getDefinition.Path, request) is { } path
            ? new EnrichmentTarget(getDefinition, setDescriptor, request, path, httpClientFactory)
            : null;
    }

    private static OperationRequest StripRouteTokens(OperationRequest request, string pathTemplate)
    {
        var routeTokens = ExtractRouteTokens(pathTemplate);
        return routeTokens.Count == 0
            ? request
            : request with
            {
                Parameters = request.Parameters
                    .Where(pair => !routeTokens.Contains(pair.Key))
                    .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
            };
    }

    internal static HashSet<string> ExtractRouteTokens(string template)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var start = template.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0)
        {
            var end = template.IndexOf('}', start + 1);
            if (end < 0)
            {
                break;
            }

            tokens.Add(template[(start + 1)..end]);
            start = template.IndexOf('{', end + 1);
        }

        return tokens;
    }

    internal static AdminApiOperationCatalog.Definition? FindPairedGet(string setOperationId)
    {
        if (!setOperationId.EndsWith(".set", StringComparison.Ordinal))
        {
            return null;
        }

        var setDefinition = AdminApiOperationCatalog.Definitions
            .FirstOrDefault(definition => string.Equals(definition.OperationId, setOperationId, StringComparison.Ordinal));
        if (setDefinition is null || setDefinition.RawBody)
        {
            return null;
        }

        var getOperationId = string.Concat(setOperationId.AsSpan(0, setOperationId.Length - ".set".Length), ".get");
        return AdminApiOperationCatalog.Definitions.FirstOrDefault(definition =>
            string.Equals(definition.OperationId, getOperationId, StringComparison.Ordinal)
            && definition.Method == HttpMethod.Get
            && string.Equals(definition.Path, setDefinition.Path, StringComparison.Ordinal));
    }

    internal static Dictionary<string, string?>? ParseCurrentObject(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || ResolveSettingsObject(document.RootElement) is not { } settingsObject)
            {
                return null;
            }

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var property in settingsObject.EnumerateObject())
            {
                values[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Null => null,
                    _ => property.Value.GetRawText(),
                };
            }

            return values;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? ResolveSettingsObject(JsonElement root)
    {
        if (!root.TryGetProperty("success", out var successProperty)
            || successProperty.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return root;
        }

        if (root.TryGetProperty("data", out var dataProperty))
        {
            return successProperty.ValueKind == JsonValueKind.True
                && dataProperty.ValueKind == JsonValueKind.Object
                ? dataProperty
                : null;
        }

        return successProperty.ValueKind == JsonValueKind.False
            || root.TryGetProperty("message", out _)
            || root.TryGetProperty("timestamp", out _)
            ? null
            : root;
    }

    private static OperationDescriptor? FindDescriptor(string operationId)
        => AdminApiOperationCatalog.Descriptors
            .FirstOrDefault(descriptor => string.Equals(descriptor.OperationId, operationId, StringComparison.Ordinal));

    private static AdminApiOperationApprovalPayload? ReadPayload(string? executionPayload)
    {
        if (string.IsNullOrWhiteSpace(executionPayload))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(
                executionPayload,
                AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? BindPath(string template, OperationRequest request)
    {
        var path = template;
        var start = path.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0)
        {
            var end = path.IndexOf('}', start + 1);
            if (end < 0)
            {
                return null;
            }

            var token = path[(start + 1)..end];
            var value = token switch
            {
                "connectionId" => request.ConnectionId ?? request.Parameters.GetValueOrDefault(token),
                "serviceName" => request.ServiceName ?? request.Parameters.GetValueOrDefault(token),
                _ => request.Parameters.GetValueOrDefault(token),
            };
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            path = string.Concat(path.AsSpan(0, start), Uri.EscapeDataString(value), path.AsSpan(end + 1));
            start = path.IndexOf('{', StringComparison.Ordinal);
        }

        return path;
    }

    private static async Task<Dictionary<string, string?>?> FetchCurrentValuesAsync(
        CurrentSettingsFetch fetch,
        CancellationToken cancellationToken)
    {
        var scheme = fetch.Context.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() is null
            ? Uri.UriSchemeHttp
            : Uri.UriSchemeHttps;
        var uri = new UriBuilder(scheme, IPAddress.Loopback.ToString(), fetch.Context.Connection.LocalPort, "/api/v1/admin" + fetch.RelativePath).Uri;
        using var message = CreateGetMessage(uri, fetch.Context);
        (IAdminApiKeyStore Store, Guid CredentialId)? minted = null;

        try
        {
            if (!RequestCredentialCatalog.HasExplicitCredential(fetch.Context.Request))
            {
                minted = await TryMintSessionLoopbackCredentialAsync(message, fetch, cancellationToken).ConfigureAwait(false);
                if (minted is null)
                {
                    return null;
                }
            }

            using var response = await fetch.HttpClientFactory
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
        finally
        {
            if (minted is not null)
            {
                await ApprovedOperationCredentialRevocation.RevokeAsync(minted.Value.Store, minted.Value.CredentialId)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task<(IAdminApiKeyStore Store, Guid CredentialId)?> TryMintSessionLoopbackCredentialAsync(
        HttpRequestMessage message,
        CurrentSettingsFetch fetch,
        CancellationToken cancellationToken)
    {
        if (!HasBrowserSessionCookie(fetch.Context)
            || !AdminApiKeyPermission.IsAuthorized(fetch.Context.User, HttpMethod.Get.Method, message.RequestUri!.AbsolutePath)
            || fetch.Context.RequestServices.GetService<IAdminApiKeyStore>() is not { } apiKeyStore)
        {
            return null;
        }

        var clock = fetch.Context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var tenantId = fetch.Proposal.TenantId
            ?? fetch.Context.RequestServices.GetService<ITenantContext>()?.TenantId;
        var createdBy = ConsolePrincipal.ResolveActorId(fetch.Context.User);
        AdminApiKeyIssueResult issued;
        try
        {
            issued = await apiKeyStore.CreateAsync(
                $"proposal-review:{fetch.Proposal.ProposalId}",
                AdminApiKeyPermission.CreateApprovedOperationGrants(HttpMethod.Get.Method, message.RequestUri.AbsolutePath, tenantId),
                clock.GetUtcNow().Add(SessionLoopbackCredentialLifetime),
                createdBy,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }

        message.Headers.TryAddWithoutValidation("X-API-Key", issued.Key);
        message.Headers.Remove("X-Honua-Tenant");
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            message.Headers.TryAddWithoutValidation("X-Honua-Tenant", tenantId);
        }

        return (apiKeyStore, issued.Record.Id);
    }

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

    private static List<string> ExtractHeaderLines(IReadOnlyList<string> storedDiff)
        => storedDiff
            .TakeWhile(static line => StoredDiffHeaderPrefixes.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();
}
