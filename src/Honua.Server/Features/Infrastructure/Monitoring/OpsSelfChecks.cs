// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal interface IOpsSelfCheckSource
{
    bool HasManagedKey { get; }

    Task<bool> ReadManagedKeyHealthAsync(CancellationToken cancellationToken);

    string CurrentVersion { get; }

    Task<IReadOnlyList<OpsIdentityProviderHealth>> ReadIdentityProvidersAsync(CancellationToken cancellationToken);

    Task<OpsPublishedRelease?> ReadLatestReleaseAsync(CancellationToken cancellationToken);

    bool MonitorsAlertSubscription { get; }

    Task<AlertSubscriptionHealth?> ReadAlertSubscriptionAsync(CancellationToken cancellationToken);

    bool MonitorsObjectStorage { get; }

    Task<bool> ReadObjectStorageReachableAsync(CancellationToken cancellationToken);

    bool MonitorsTemporaryStorage => false;

    IReadOnlyList<string> ReadUnusableTemporaryStorageSettings() => [];

    bool MonitorsSignInFailures => false;

    Task<int> ReadActiveSignInLockoutCountAsync(CancellationToken cancellationToken) => Task.FromResult(0);

    bool MonitorsAlertDeliveryHealth => false;

    AlertDeliveryHealthSnapshot? ReadAlertDeliveryHealth() => null;

    bool MonitorsAlertDeliverySinks => false;

    Task<IReadOnlyList<AlertSinkSelfCheckResult>> ReadAlertDeliverySinksAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AlertSinkSelfCheckResult>>([]);
}

internal sealed record OpsIdentityProviderHealth(Guid ProviderId, bool IsReachable);

internal sealed record OpsPublishedRelease(string Version, Uri ReleaseNotes);

internal sealed record OpsSelfCheckEvaluation(IReadOnlyList<OpsFinding> Findings, IReadOnlyList<EvidenceSourceEnvelope> Sources);

internal sealed partial class OpsSelfChecks(TimeProvider clock, IOpsSelfCheckSource source, ILogger<OpsSelfChecks>? logger = null) : IDisposable
{
    internal const string ManagedKeyRule = "key-ring-unavailable";
    internal const string IdentityProviderRule = "idp-unreachable";
    internal const string ReleaseRule = "honua-release-available";
    internal const string AlertSubscriptionRule = "ops-alert-subscription-unconfirmed";
    internal const string CollectionRule = "self-check-unavailable";
    internal const string ObjectStorageRule = "object-storage-unreachable";
    internal const string TemporaryStorageRule = "temporary-storage-unusable";
    internal const string SignInFailuresRule = "repeated-sign-in-failures";
    internal const string AlertDeliveryDegradedRule = "alert-delivery-degraded";
    internal const string AlertSinkUnhealthyRule = "alert-sink-unhealthy";
    private const string SourceIdPrefix = "honua_ops_findings.self-check.";
    private const string AlertSubscriptionComponent = "alert-subscription";
    internal const string SignInProvidersComponent = "sign-in-providers";
    private const string ReleaseFeedComponent = "public-release-feed";
    internal const string KeyRingComponent = "key-ring";
    private const string SignInFailuresComponent = "sign-in-failures";
    internal const string ObjectStorageComponent = "object-storage";
    private const string TemporaryStorageComponent = "temporary-storage";
    private const string AlertDeliveryHealthComponent = "alert-delivery-health";
    internal const string AlertDeliverySinksComponent = "alert-delivery-sinks";

    internal static readonly FrozenDictionary<string, string> SourceIdByRule = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [ManagedKeyRule] = SourceIdPrefix + KeyRingComponent,
        [IdentityProviderRule] = SourceIdPrefix + SignInProvidersComponent,
        [ReleaseRule] = SourceIdPrefix + ReleaseFeedComponent,
        [AlertSubscriptionRule] = SourceIdPrefix + AlertSubscriptionComponent,
        [ObjectStorageRule] = SourceIdPrefix + ObjectStorageComponent,
        [TemporaryStorageRule] = SourceIdPrefix + TemporaryStorageComponent,
        [SignInFailuresRule] = SourceIdPrefix + SignInFailuresComponent,
        [AlertDeliveryDegradedRule] = SourceIdPrefix + AlertDeliveryHealthComponent,
        [AlertSinkUnhealthyRule] = SourceIdPrefix + AlertDeliverySinksComponent,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly SemaphoreSlim _gate = new(1, 1);
    // ADR-0086 exception: these sampled health observations never authorize requests.
    // Persisted providers refresh before every five-minute probe; the configuration-independent
    // public release feed is sampled daily. Key-custody probes run once a minute.
    private DateTimeOffset? _keyReadAt;
    private DateTimeOffset? _providersReadAt;
    private DateTimeOffset? _releaseReadAt;
    private DateTimeOffset? _subscriptionReadAt;
    private DateTimeOffset? _objectStorageReadAt;
    private DateTimeOffset? _temporaryStorageReadAt;
    private DateTimeOffset? _signInFailuresReadAt;
    private DateTimeOffset? _alertDeliveryHealthReadAt;
    private DateTimeOffset? _alertDeliverySinksReadAt;
    // A failed feed read retries after five minutes, doubling to hourly, instead of leaving its warning up for a day;
    // the cap keeps several replicas inside the feed's unauthenticated hourly quota.
    private TimeSpan _releaseInterval = ReleaseInterval;
    private static readonly TimeSpan ReleaseInterval = TimeSpan.FromDays(1);
    private static readonly TimeSpan FailedReleaseRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumReleaseRetry = TimeSpan.FromHours(1);
    private readonly ILogger _logger = logger ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private readonly OpsFindingsCollectionLedger _ledger = new();
    private OpsSelfCheckEvaluation _keySample = new([], []);
    private OpsSelfCheckEvaluation _providerSample = new([], []);
    private OpsSelfCheckEvaluation _releaseSample = new([], []);
    private OpsSelfCheckEvaluation _subscriptionSample = new([], []);
    private OpsSelfCheckEvaluation _objectStorageSample = new([], []);
    private OpsSelfCheckEvaluation _temporaryStorageSample = new([], []);
    private OpsSelfCheckEvaluation _signInFailuresSample = new([], []);
    private OpsSelfCheckEvaluation _alertDeliveryHealthSample = new([], []);
    private OpsSelfCheckEvaluation _alertDeliverySinksSample = new([], []);
    private int _lastFailureCount = -1;

    internal int? LastFailureCount
    {
        get
        {
            var value = Volatile.Read(ref _lastFailureCount);
            return value < 0 ? null : value;
        }
    }

    public async Task<IReadOnlyList<OpsFinding>> EvaluateAsync(CancellationToken cancellationToken = default)
        => (await EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false)).Findings;

    public async Task<OpsSelfCheckEvaluation> EvaluateWithEvidenceAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            await RefreshPlatformSamplesAsync(now, cancellationToken).ConfigureAwait(false);
            await RefreshDependencySamplesAsync(now, cancellationToken).ConfigureAwait(false);
            OpsSelfCheckEvaluation[] samples =
            [
                _providerSample,
                _releaseSample,
                _keySample,
                _subscriptionSample,
                _objectStorageSample,
                _temporaryStorageSample,
                _signInFailuresSample,
                _alertDeliveryHealthSample,
                _alertDeliverySinksSample,
            ];
            var findings = samples.SelectMany(sample => sample.Findings).ToArray();
            var failureCount = findings.Count(static finding =>
                finding.Severity is OpsFindingSeverity.Warning or OpsFindingSeverity.Critical);
            Volatile.Write(ref _lastFailureCount, failureCount);
            return new(findings, [.. samples.SelectMany(sample => sample.Sources)]);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshPlatformSamplesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_providersReadAt is null || now - _providersReadAt >= TimeSpan.FromMinutes(5))
        {
            (_providerSample, _) = await CollectAsync(new(ReadProvidersAsync, SignInProvidersComponent, TimeSpan.FromMinutes(5)), now, cancellationToken).ConfigureAwait(false);
            _providersReadAt = now;
        }
        if (_releaseReadAt is null || now - _releaseReadAt >= _releaseInterval)
        {
            (_releaseSample, var succeeded) = await CollectAsync(new(ReadReleaseAsync, ReleaseFeedComponent, ReleaseInterval), now, cancellationToken).ConfigureAwait(false);
            _releaseReadAt = now;
            _releaseInterval = succeeded ? ReleaseInterval : NextReleaseRetry(_releaseInterval);
        }
        if (source.MonitorsSignInFailures && (_signInFailuresReadAt is null || now - _signInFailuresReadAt >= TimeSpan.FromMinutes(1)))
        {
            (_signInFailuresSample, _) = await CollectAsync(new(ReadSignInFailuresAsync, SignInFailuresComponent, TimeSpan.FromMinutes(1)), now, cancellationToken).ConfigureAwait(false);
            _signInFailuresReadAt = now;
        }
    }

    private async Task RefreshDependencySamplesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (source.HasManagedKey && (_keyReadAt is null || now - _keyReadAt >= TimeSpan.FromMinutes(1)))
        {
            (_keySample, _) = await CollectAsync(new(ReadManagedKeyAsync, KeyRingComponent, TimeSpan.FromMinutes(1)), now, cancellationToken).ConfigureAwait(false);
            _keyReadAt = now;
        }
        if (source.MonitorsAlertSubscription && (_subscriptionReadAt is null || now - _subscriptionReadAt >= TimeSpan.FromMinutes(5)))
        {
            _subscriptionSample = await SampleAlertSubscriptionAsync(now, cancellationToken).ConfigureAwait(false);
            _subscriptionReadAt = now;
        }
        if (source.MonitorsObjectStorage && (_objectStorageReadAt is null || now - _objectStorageReadAt >= TimeSpan.FromMinutes(1)))
        {
            (_objectStorageSample, _) = await CollectAsync(new(ReadObjectStorageAsync, ObjectStorageComponent, TimeSpan.FromMinutes(1)), now, cancellationToken).ConfigureAwait(false);
            _objectStorageReadAt = now;
        }
        if (source.MonitorsTemporaryStorage && (_temporaryStorageReadAt is null || now - _temporaryStorageReadAt >= TimeSpan.FromMinutes(1)))
        {
            (_temporaryStorageSample, _) = await CollectAsync(new(ReadTemporaryStorageAsync, TemporaryStorageComponent, TimeSpan.FromMinutes(1)), now, cancellationToken).ConfigureAwait(false);
            _temporaryStorageReadAt = now;
        }
        if (source.MonitorsAlertDeliveryHealth && (_alertDeliveryHealthReadAt is null || now - _alertDeliveryHealthReadAt >= TimeSpan.FromMinutes(1)))
        {
            (_alertDeliveryHealthSample, _) = await CollectAsync(new(ReadAlertDeliveryHealthAsync, AlertDeliveryHealthComponent, TimeSpan.FromMinutes(1)), now, cancellationToken).ConfigureAwait(false);
            _alertDeliveryHealthReadAt = now;
        }
        if (source.MonitorsAlertDeliverySinks && (_alertDeliverySinksReadAt is null || now - _alertDeliverySinksReadAt >= TimeSpan.FromMinutes(5)))
        {
            _alertDeliverySinksSample = await SampleAlertDeliverySinksAsync(now, cancellationToken).ConfigureAwait(false);
            _alertDeliverySinksReadAt = now;
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<(OpsSelfCheckEvaluation Sample, bool Succeeded)> CollectAsync(CollectionRequest request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var collection = new OpsFindingsStoreCollection(SourceIdPrefix + request.Component,
            EvidencePostureVocabulary.BackendKinds.InProcess, request.Component, clock);
        var result = await collection.ReadAsync(request.Component,
            token => ReadLoggingFailureAsync(request, now, token), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<OpsFinding> findings = result.Succeeded ? result.Value!
            : [CreateFinding(new(CollectionRule, new() { WorkloadId = request.Component }, now),
                new(OpsFindingSeverity.Warning, "A scheduled health check could not finish",
                "Check the configuration store and server's outbound connectivity. This check will retry on its next scheduled run."))];
        return (new(findings, [collection.Publish(_ledger, request.MaximumAge)]), result.Succeeded);
    }

    // The finding stays generic; the log names the failure class without the exception message, which may carry an address or secret.
    private async Task<IReadOnlyList<OpsFinding>> ReadLoggingFailureAsync(CollectionRequest request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            return await request.Read(now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SelfCheckFailed(_logger, request.Component, DescribeFailure(ex));
            throw;
        }
    }

    private static TimeSpan NextReleaseRetry(TimeSpan previous) => previous >= ReleaseInterval
        ? FailedReleaseRetry
        : TimeSpan.FromTicks(Math.Min(previous.Ticks * 2, MaximumReleaseRetry.Ticks));

    internal static string DescribeFailure(Exception exception) => exception switch
    {
        TimeoutException => "timeout",
        HttpRequestException { InnerException: TimeoutException } => "timeout",
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        HttpRequestException http => $"{nameof(HttpRequestException)}:{http.HttpRequestError}",
        _ => exception.GetType().Name,
    };

    [LoggerMessage(9499, LogLevel.Warning, "Scheduled health check {Component} could not finish ({FailureClass})")]
    internal static partial void SelfCheckFailed(ILogger logger, string component, string failureClass);

    private async Task<IReadOnlyList<OpsFinding>> ReadManagedKeyAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await source.ReadManagedKeyHealthAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }
        return [CreateFinding(new(ManagedKeyRule, new() { WorkloadId = "data-protection-key-ring" }, now), new(
            OpsFindingSeverity.Critical, "Honua cannot access the key-ring wrapping key",
            "Check the managed key service and restore this deployment's access to its retained wrapping key."))];
    }

    private Task<IReadOnlyList<OpsFinding>> ReadAlertDeliveryHealthAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var snapshot = source.ReadAlertDeliveryHealth();
        if (snapshot is null)
        {
            return Task.FromResult<IReadOnlyList<OpsFinding>>([]);
        }

        var findings = snapshot.Channels
            .Where(static c => c.Status is AlertDeliverySinkHealthStatus.Degraded or AlertDeliverySinkHealthStatus.Unhealthy)
            .Select(channel =>
            {
                var severity = channel.Status == AlertDeliverySinkHealthStatus.Unhealthy
                    ? OpsFindingSeverity.Critical
                    : OpsFindingSeverity.Warning;
                var channelName = channel.ChannelType.ToString();
                var lastFailure = channel.LastFailureAt?.ToString("u", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
                return CreateFinding(
                    new(AlertDeliveryDegradedRule, new() { Channel = channelName }, now),
                    new(
                        severity,
                        channel.Status == AlertDeliverySinkHealthStatus.Unhealthy
                            ? $"Alert delivery on {channelName} is failing persistently"
                            : $"Alert delivery on {channelName} is degraded",
                        $"Recent delivery outcomes on {channelName}: {channel.RecentFailureCount} failure(s), {channel.RecentSuccessCount} success(es), {channel.ConsecutiveFailureCount} consecutive failure(s); last failure at {lastFailure}. Check sink configuration and downstream availability."));
            })
            .ToArray();
        return Task.FromResult<IReadOnlyList<OpsFinding>>(findings);
    }

    // A role that may send but not read the topic or queue fails the probe while deliveries work. Without a delivery that
    // proves it either way, that sink is unknown: the source is unavailable and an earlier finding on the channel stays.
    private async Task<OpsSelfCheckEvaluation> SampleAlertDeliverySinksAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        string[] unknownChannels = [];
        var (sample, succeeded) = await CollectAsync(new(async (time, token) =>
        {
            var results = await source.ReadAlertDeliverySinksAsync(token).ConfigureAwait(false);
            unknownChannels = ChannelsWithoutEvidence(results);
            return AlertDeliverySinkFindings(results, time);
        }, AlertDeliverySinksComponent, TimeSpan.FromMinutes(5)), now, cancellationToken).ConfigureAwait(false);
        if (!succeeded || unknownChannels.Length == 0)
        {
            return sample;
        }

        var earlierFindings = _alertDeliverySinksSample.Findings.Where(finding => unknownChannels.Contains(finding.Subject.Channel));
        return UnavailableSample([.. sample.Findings, .. earlierFindings], AlertDeliverySinksComponent);
    }

    private string[] ChannelsWithoutEvidence(IReadOnlyList<AlertSinkSelfCheckResult> results)
    {
        var failedChecks = _alertDeliverySinksSample.Findings.ToLookup(static finding => finding.Subject.Channel);
        var deliveringChannels = (source.ReadAlertDeliveryHealth()?.Channels ?? [])
            .Where(channel => channel is { LastSuccessAt: not null, ConsecutiveFailureCount: 0 }
                && failedChecks[channel.ChannelType.ToString()].All(failed => channel.LastSuccessAt > failed.DetectedAt))
            .Select(static channel => channel.ChannelType)
            .ToHashSet();
        return results
            .Where(result => result.Status == AlertSinkCheckStatus.Unauthorized && !deliveringChannels.Contains(result.ChannelType))
            .Select(static result => result.ChannelType.ToString())
            .ToArray();
    }

    private static OpsFinding[] AlertDeliverySinkFindings(IReadOnlyList<AlertSinkSelfCheckResult> results, DateTimeOffset now)
        => results
            .Where(static result => result.Status is not (AlertSinkCheckStatus.Healthy or AlertSinkCheckStatus.Unauthorized))
            .Select(result => CreateFinding(
                new(AlertSinkUnhealthyRule, new() { Channel = result.ChannelType.ToString() }, now),
                new(
                    OpsFindingSeverity.Critical,
                    $"Alert sink {result.ChannelType} failed self-check ({result.Status})",
                    result.Summary)))
            .ToArray();

    private static OpsSelfCheckEvaluation UnavailableSample(IReadOnlyList<OpsFinding> findings, string component)
        => new(findings, [EvidencePostureFactory.Unavailable(
            SourceIdPrefix + component, EvidencePostureVocabulary.BackendKinds.InProcess,
            component, EvidencePostureVocabulary.ReasonCodes.SourceUnavailable)]);

    private async Task<IReadOnlyList<OpsFinding>> ReadObjectStorageAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await source.ReadObjectStorageReachableAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }
        return [CreateFinding(new(ObjectStorageRule, new() { WorkloadId = "output-object-store" }, now), new(
            OpsFindingSeverity.Critical, "Honua cannot reach its object storage",
            "Exports, analysis results and large imports that write to object storage will fail. Check that the bucket exists and that the server's role can still list and write it."))];
    }

    private Task<IReadOnlyList<OpsFinding>> ReadTemporaryStorageAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = source.ReadUnusableTemporaryStorageSettings();
        return Task.FromResult<IReadOnlyList<OpsFinding>>(settings.Count == 0 ? [] :
            [CreateFinding(new(TemporaryStorageRule, new() { WorkloadId = TemporaryStorageComponent }, now), new(
                OpsFindingSeverity.Critical, "Honua cannot write its temporary files",
                $"Uploads and exports that need temporary files will fail. Check that the directory in {string.Join(" and ", settings)} has free space and that the service user owns it and can write to it."))]);
    }

    private async Task<IReadOnlyList<OpsFinding>> ReadSignInFailuresAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var lockedOutSources = await source.ReadActiveSignInLockoutCountAsync(cancellationToken).ConfigureAwait(false);
        if (lockedOutSources <= 0)
        {
            return [];
        }
        var explanation = lockedOutSources == 1
            ? "1 client source is currently temporarily locked out after repeated failed sign-in attempts. Check authentication audit logs for misconfigured clients or credential guessing; this notice clears once the lockout window expires."
            : $"{lockedOutSources} client sources are currently temporarily locked out after repeated failed sign-in attempts. Check authentication audit logs for misconfigured clients or credential guessing; this notice clears once the lockout windows expire.";
        return [CreateFinding(new(SignInFailuresRule, new() { WorkloadId = "sign-in" }, now), new(
            OpsFindingSeverity.Warning, "Repeated failed sign-in attempts detected", explanation))];
    }

    private async Task<IReadOnlyList<OpsFinding>> ReadProvidersAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var providers = await source.ReadIdentityProvidersAsync(cancellationToken).ConfigureAwait(false);
        return providers.Where(provider => !provider.IsReachable).Select(provider => CreateFinding(
            new(IdentityProviderRule, new() { WorkloadId = provider.ProviderId.ToString("D") }, now),
            new(OpsFindingSeverity.Critical, "A sign-in provider cannot be reached",
            "Admin sign-in through this provider may fail. Ask an administrator to check the provider and its discovery address. Public maps continue to work."))).ToArray();
    }

    private async Task<IReadOnlyList<OpsFinding>> ReadReleaseAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var release = await source.ReadLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
        if (release is null || !OpsReleaseVersion.IsNewer(source.CurrentVersion, release.Version))
        {
            return [];
        }
        return [CreateFinding(new(ReleaseRule, new() { ReleaseVersion = release.Version }, now),
            new(OpsFindingSeverity.Info, "A new Honua version is available",
            $"Honua {release.Version} is available. Read the release notes at {release.ReleaseNotes.AbsoluteUri}. An administrator must approve an upgrade; this notice does not install it."))];
    }

    // A topic the server may not read is unknown, not healthy: the source is unavailable and an earlier finding stays.
    private async Task<OpsSelfCheckEvaluation> SampleAlertSubscriptionAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var read = false;
        var (sample, succeeded) = await CollectAsync(new(async (time, token) =>
        {
            var subscription = await source.ReadAlertSubscriptionAsync(token).ConfigureAwait(false);
            read = subscription is not null;
            return AlertSubscriptionFindings(subscription, time);
        }, AlertSubscriptionComponent, TimeSpan.FromMinutes(5)), now, cancellationToken).ConfigureAwait(false);
        if (!succeeded || read)
        {
            return sample;
        }
        return UnavailableSample(_subscriptionSample.Findings, AlertSubscriptionComponent);
    }

    private static IReadOnlyList<OpsFinding> AlertSubscriptionFindings(AlertSubscriptionHealth? subscription, DateTimeOffset now)
    {
        if (subscription is null || subscription.Confirmed > 0)
        {
            return [];
        }
        var message = subscription.Pending > 0
            ? new FindingMessage(OpsFindingSeverity.Critical, "Operations email not confirmed: alerts are going nowhere",
                "The operations email address has not confirmed its subscription, so site-down, watchdog and server notices reach nobody. Open the confirmation email sent to that address and click its link, or ask an administrator to resend it.")
            : new FindingMessage(OpsFindingSeverity.Critical, "No operations email: alerts are going nowhere",
                "No email address is subscribed to operations alerts, so site-down, watchdog and server notices reach nobody. Ask an administrator to subscribe an operations email address and confirm it.");
        return [CreateFinding(new(AlertSubscriptionRule, new() { WorkloadId = "ops-alert-topic" }, now), message)];
    }

    private sealed record CollectionRequest(
        Func<DateTimeOffset, CancellationToken, Task<IReadOnlyList<OpsFinding>>> Read,
        string Component, TimeSpan MaximumAge);

    private sealed record FindingIdentity(string Rule, OpsFindingSubject Subject, DateTimeOffset Now);
    private sealed record FindingMessage(OpsFindingSeverity Severity, string Title, string Explanation);

    private static OpsFinding CreateFinding(FindingIdentity identity, FindingMessage message) => new()
    {
        Id = OpsFindingId.Create(identity.Rule, identity.Subject),
        Rule = identity.Rule,
        Subject = identity.Subject,
        DetectedAt = identity.Now,
        Severity = message.Severity,
        Title = message.Title,
        Explanation = message.Explanation,
        EvidenceRefs = [identity.Rule]
    };
}
