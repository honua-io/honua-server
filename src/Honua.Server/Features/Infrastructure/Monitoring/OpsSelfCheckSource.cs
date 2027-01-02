// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Infrastructure.Configuration;

namespace Honua.Infrastructure.Monitoring;

internal sealed record OpsSelfCheckEnvironment(ManagedKeyRingProtection? Ring, string CurrentVersion)
{
    public IAlertSubscriptionHealthReader? AlertSubscription { get; init; }

    public IHealthCheck? ObjectStorage { get; init; }

    public TemporaryFileOptions? TemporaryFiles { get; init; }

    public IAuthenticationFailureLimiter? AuthenticationFailureLimiter { get; init; }

    public IAuthenticationFailureLedger? AuthenticationFailureLedger { get; init; }

    public IAlertDeliveryHealthTracker? AlertDeliveryHealth { get; init; }

    public IReadOnlyList<IAlertDeliverySelfCheck>? AlertDeliverySelfChecks { get; init; }

    public ILogger<OpsSelfCheckSource>? Logger { get; init; }

    public TimeSpan? RequestTimeout { get; init; }

    public static string ReadVersion() => typeof(OpsSelfCheckSource).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}

internal sealed partial class OpsSelfCheckSource(
    IHttpClientFactory clients,
    Func<CancellationToken, Task<IReadOnlyList<OidcProviderRegistration>>> providers,
    OpsSelfCheckEnvironment environment) : IOpsSelfCheckSource
{
    internal const string HttpClientName = "honua-self-checks";
    internal const int MaximumResponseBytes = 65536;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    internal const string ReleasesEndpoint = "https://api.github.com/repos/honua-io/honua-server/releases/latest";

    private TimeSpan EffectiveTimeout => environment.RequestTimeout ?? RequestTimeout;

    public bool HasManagedKey => environment.Ring is not null;

    public async Task<bool> ReadManagedKeyHealthAsync(CancellationToken cancellationToken)
    {
        var ring = environment.Ring ?? throw new InvalidOperationException("Key-ring protection is not configured.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(EffectiveTimeout);
        try
        {
            await ring.VerifyKeyAsync(budget.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogSelfCheckFailure(OpsSelfChecks.KeyRingComponent, "timeout");
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogSelfCheckFailure(OpsSelfChecks.KeyRingComponent, OpsSelfChecks.DescribeFailure(ex));
            return false;
        }
    }

    private void LogSelfCheckFailure(string component, string failureClass)
    {
        if (environment.Logger is { } logger)
        {
            OpsSelfChecks.SelfCheckFailed(logger, component, failureClass);
        }
    }

    public string CurrentVersion => environment.CurrentVersion;
    public bool MonitorsAlertSubscription => environment.AlertSubscription is not null;

    public Task<AlertSubscriptionHealth?> ReadAlertSubscriptionAsync(CancellationToken cancellationToken)
        => environment.AlertSubscription?.ReadAsync(cancellationToken) ?? Task.FromResult<AlertSubscriptionHealth?>(null);

    public bool MonitorsObjectStorage => environment.ObjectStorage is not null;

    public bool MonitorsTemporaryStorage => environment.TemporaryFiles is not null;

    public IReadOnlyList<string> ReadUnusableTemporaryStorageSettings()
        => environment.TemporaryFiles is { } files
            ? [.. TemporaryDirectories.Prepare(Path.GetTempPath(), files.StorageDirectory).Select(static fault => fault.Setting)]
            : [];

    public bool MonitorsSignInFailures => environment.AuthenticationFailureLimiter is not null
        || environment.AuthenticationFailureLedger is not null;

    public bool MonitorsAlertDeliveryHealth => environment.AlertDeliveryHealth is not null;

    public AlertDeliveryHealthSnapshot? ReadAlertDeliveryHealth()
        => environment.AlertDeliveryHealth?.GetSnapshot();

    public bool MonitorsAlertDeliverySinks => environment.AlertDeliverySelfChecks is { Count: > 0 };

    public async Task<IReadOnlyList<AlertSinkSelfCheckResult>> ReadAlertDeliverySinksAsync(CancellationToken cancellationToken)
    {
        if (environment.AlertDeliverySelfChecks is not { Count: > 0 } checks)
        {
            return [];
        }

        var results = new List<AlertSinkSelfCheckResult>(checks.Count);
        foreach (var check in checks)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(EffectiveTimeout);
            try
            {
                results.Add(await check.CheckAsync(budget.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                LogSelfCheckFailure(OpsSelfChecks.AlertDeliverySinksComponent, "timeout");
                results.Add(new AlertSinkSelfCheckResult(
                    check.ChannelType,
                    AlertSinkCheckStatus.Unreachable,
                    $"Alert sink {check.ChannelType} self-check failed."));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogSelfCheckFailure(OpsSelfChecks.AlertDeliverySinksComponent, OpsSelfChecks.DescribeFailure(ex));
                results.Add(new AlertSinkSelfCheckResult(
                    check.ChannelType,
                    AlertSinkCheckStatus.Unreachable,
                    $"Alert sink {check.ChannelType} self-check failed."));
            }
        }

        return results;
    }

    public async Task<int> ReadActiveSignInLockoutCountAsync(CancellationToken cancellationToken)
    {
        var localCount = environment.AuthenticationFailureLimiter?.ActiveRefusalCount() ?? 0;
        if (environment.AuthenticationFailureLedger is not { } ledger)
        {
            return localCount;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(EffectiveTimeout);
        var sharedRefusals = await ledger.ReadRefusalsAsync(budget.Token).ConfigureAwait(false);
        return Math.Max(localCount, sharedRefusals.Count);
    }

    public async Task<bool> ReadObjectStorageReachableAsync(CancellationToken cancellationToken)
    {
        var check = environment.ObjectStorage ?? throw new InvalidOperationException("Object storage is not configured.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(EffectiveTimeout);
        try
        {
            var result = await check.CheckHealthAsync(new HealthCheckContext(), budget.Token).ConfigureAwait(false);
            return result.Status == HealthStatus.Healthy;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogSelfCheckFailure(OpsSelfChecks.ObjectStorageComponent, "timeout");
            return false;
        }
    }

    public async Task<IReadOnlyList<OpsIdentityProviderHealth>> ReadIdentityProvidersAsync(CancellationToken cancellationToken)
    {
        var registrations = (await providers(cancellationToken).ConfigureAwait(false))
            .Where(provider => provider.Enabled).ToArray();
        var results = new OpsIdentityProviderHealth[registrations.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, registrations.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (index, token) =>
            {
                var provider = registrations[index];
                var id = Guid.TryParse(provider.Key, out var parsed) ? parsed
                    : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(provider.Key)).AsSpan(0, 16));
                var healthy = await ProbeProviderAsync(provider, id, token).ConfigureAwait(false);
                results[index] = new(id, healthy);
            }).ConfigureAwait(false);
        return results;
    }

    private async Task<bool> ProbeProviderAsync(OidcProviderRegistration provider, Guid providerId, CancellationToken cancellationToken)
    {
        if (!provider.IsValid || string.IsNullOrEmpty(provider.Authority))
        {
            LogSelfCheckFailure(OpsSelfChecks.SignInProvidersComponent, "invalid-configuration");
            return false;
        }
        var configuration = new OidcProviderConfiguration
        {
            ProviderId = providerId,
            Name = provider.DisplayName,
            ProviderType = provider.Type,
            Authority = provider.Authority,
            ClientId = provider.ClientId ?? string.Empty,
            Enabled = provider.Enabled
        };
        var result = await OidcProviderDiscoveryProbe.TestAsync(
            configuration, new OidcDiscoveryProbeContext(clients, environment.Logger), cancellationToken).ConfigureAwait(false);
        return result.IsReachable;
    }

    public async Task<OpsPublishedRelease?> ReadLatestReleaseAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(EffectiveTimeout);
        try
        {
            using var document = await ReadDocumentAsync(new Uri(ReleasesEndpoint), timeout.Token).ConfigureAwait(false);
            if (document is null)
            {
                return null;
            }
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("html_url", out var notes) || notes.ValueKind != JsonValueKind.String
                || !Uri.TryCreate(notes.GetString(), UriKind.Absolute, out var uri)
                || !IsReleaseNotesUri(uri))
            {
                throw new JsonException("Invalid public release metadata.");
            }
            return new(tag.GetString()!, uri);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Public release check timed out.", new TimeoutException());
        }
    }

    private async Task<JsonDocument?> ReadDocumentAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Honua-Server-SelfChecks/1.0");
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound && uri.AbsoluteUri == ReleasesEndpoint)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, cancellationToken).ConfigureAwait(false);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false),
            new JsonDocumentOptions { MaxDepth = 16 });
    }

    internal static bool IsReleaseNotesUri(Uri uri) => uri.Scheme == Uri.UriSchemeHttps
        && uri.Host == "github.com" && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
        && uri.AbsolutePath.StartsWith("/honua-io/honua-server/releases/tag/", StringComparison.Ordinal);
}
