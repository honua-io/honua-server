// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsSelfChecksTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_HealthyManagedKey_ProbesCustodyOnce()
    {
        var source = new FakeSource { HasManagedKey = true };
        using var checks = new OpsSelfChecks(new TestClock(), source);
        Assert.Empty(await checks.EvaluateAsync());
        Assert.Equal(1, source.KeyReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_UnconfiguredKey_SkipsCustodyProbe()
    {
        var source = new FakeSource { HasManagedKey = false };
        using var checks = new OpsSelfChecks(new TestClock(), source);
        Assert.Empty(await checks.EvaluateAsync());
        Assert.Equal(0, source.KeyReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ManagedKeyOutage_ReportsAndClearsAfterRecovery()
    {
        var clock = new TestClock();
        var source = new FakeSource { HasManagedKey = true, KeyOnline = false };
        using var checks = new OpsSelfChecks(clock, source);
        var finding = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.ManagedKeyRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        source.KeyOnline = true;
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(finding.Id, Assert.Single(await checks.EvaluateAsync()).Id);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(await checks.EvaluateAsync());
        Assert.Equal(2, source.KeyReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ObjectStorage_Unreachable_ReportsAndResolvesWhenItComesBack()
    {
        var clock = new TestClock();
        var source = new FakeSource { MonitorsObjectStorage = true, ObjectStorageReachable = false };
        using var checks = new OpsSelfChecks(clock, source);

        var finding = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.ObjectStorageRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);

        source.ObjectStorageReachable = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task TemporaryStorage_Unusable_ReportsAndResolvesWhenItWorksAgain()
    {
        var clock = new TestClock();
        var source = new FakeSource { MonitorsTemporaryStorage = true, UnusableTemporaryStorageSettings = ["TMPDIR"] };
        using var checks = new OpsSelfChecks(clock, source);

        var finding = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.TemporaryStorageRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);

        source.UnusableTemporaryStorageSettings = [];
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ObjectStorage_NotConfigured_IsNotProbed()
    {
        var source = new FakeSource { MonitorsObjectStorage = false, ObjectStorageReachable = false };
        using var checks = new OpsSelfChecks(new TestClock(), source);

        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SignInFailures_BelowThreshold_YieldsNoFinding()
    {
        var clock = new TestClock();
        var limiter = CreateSignInLimiter(clock, threshold: 3, blockDuration: TimeSpan.FromMinutes(15));
        RecordFailedSignIns(limiter, "198.51.100.10", count: 2);
        var source = new OpsSelfCheckSource(
            Substitute.For<IHttpClientFactory>(),
            _ => Task.FromResult<IReadOnlyList<OidcProviderRegistration>>([]),
            new OpsSelfCheckEnvironment(null, "2026.1") { AuthenticationFailureLimiter = limiter });
        using var checks = new OpsSelfChecks(clock, new SignInOnlySource(source));

        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task SignInFailures_AboveThreshold_YieldsOneWarningAndResolvesAfterLockout()
    {
        var clock = new TestClock();
        var limiter = CreateSignInLimiter(clock, threshold: 3, blockDuration: TimeSpan.FromMinutes(15));
        RecordFailedSignIns(limiter, "198.51.100.10", count: 3);
        RecordFailedSignIns(limiter, "198.51.100.11", count: 3);
        var source = new OpsSelfCheckSource(
            Substitute.For<IHttpClientFactory>(),
            _ => Task.FromResult<IReadOnlyList<OidcProviderRegistration>>([]),
            new OpsSelfCheckEnvironment(null, "2026.1") { AuthenticationFailureLimiter = limiter });
        using var checks = new OpsSelfChecks(clock, new SignInOnlySource(source));

        var finding = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.SignInFailuresRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Warning, finding.Severity);
        Assert.DoesNotContain("198.51.100", finding.Explanation, StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task IdentityProvider_UnreachableCachedForFiveMinutes_ThenRecoveryClearsFinding()
    {
        var clock = new TestClock();
        var providerId = Guid.NewGuid();
        var source = new FakeSource { Providers = [new(providerId, false), new(Guid.NewGuid(), true)] };
        using var checks = new OpsSelfChecks(clock, source);
        var finding = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.IdentityProviderRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Equal(providerId.ToString("D"), finding.Subject.WorkloadId);
        Assert.Null(finding.RecommendedAction);

        source.Providers = [new(providerId, true)];
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(finding.Id, Assert.Single(await checks.EvaluateAsync()).Id);
        Assert.Equal(1, source.ProviderReads);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(await checks.EvaluateAsync());
        Assert.Equal(2, source.ProviderReads);
        Assert.Equal(1, source.ReleaseReads);
    }

    [UnitTheory]
    [InlineData("2026.1-rc.2", "2026.1-rc.3", true)]
    [InlineData("2026.1-rc.9", "2026.1-rc.10", true)]
    [InlineData("2026.1-rc.3", "2026.1", true)]
    [InlineData("2026.1", "2026.1-rc.3", false)]
    [InlineData("2026.1", "2026.2", true)]
    [InlineData("2026.2", "2026.1", false)]
    [InlineData("2026.1+commit", "v2026.1", false)]
    [InlineData("unknown", "2026.1", false)]
    [InlineData("2026.1", "garbage", false)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Release_OnlyNewerVersion_ProducesInformation(string current, string latest, bool newer)
    {
        var source = new FakeSource { CurrentVersion = current, Release = new(latest, ReleaseNotes) };
        using var checks = new OpsSelfChecks(new TestClock(), source);
        var findings = await checks.EvaluateAsync();
        if (!newer)
        {
            Assert.DoesNotContain(findings, finding => finding.Rule == OpsSelfChecks.ReleaseRule);
            return;
        }

        var finding = Assert.Single(findings);
        Assert.Equal(OpsSelfChecks.ReleaseRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Info, finding.Severity);
        Assert.Contains(ReleaseNotes.AbsoluteUri, finding.Explanation, StringComparison.Ordinal);
        Assert.Null(finding.RecommendedAction);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Release_DailyCadence_UsesCachedObservationUntilNextDay()
    {
        var clock = new TestClock();
        var source = new FakeSource { Release = new("2026.2", ReleaseNotes) };
        using var checks = new OpsSelfChecks(clock, source);
        var first = Assert.Single(await checks.EvaluateAsync());
        clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal(first.Id, Assert.Single(await checks.EvaluateAsync()).Id);
        Assert.Equal(1, source.ReleaseReads);
        source.Release = null;
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(await checks.EvaluateAsync());
        Assert.Equal(2, source.ReleaseReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evidence_DailyReleaseCache_RemainsActionableAfterProviderRefresh()
    {
        var clock = new TestClock();
        var source = new FakeSource { Release = new("2026.2", ReleaseNotes) };
        using var checks = new OpsSelfChecks(clock, source);
        var initial = await checks.EvaluateWithEvidenceAsync();
        clock.Advance(TimeSpan.FromMinutes(6));

        var refreshed = await checks.EvaluateWithEvidenceAsync();
        var posture = EvidencePostureFactory.Build(clock.Now,
            EvidencePostureFactory.Aggregate("test.self-checks", "test", TimeSpan.FromMinutes(5), refreshed.Sources));

        Assert.Equal(EvidencePostureVocabulary.Completeness.Complete, posture.Status);
        Assert.Equal(initial.Sources.Min(item => item.ObservedAt), Assert.Single(posture.Sources).ObservedAt);
        Assert.Equal(2, source.ProviderReads);
        Assert.Equal(1, source.ReleaseReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ConcurrentEvaluations_ShareOneProbePerCadence()
    {
        var source = new FakeSource { ProbeGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var checks = new OpsSelfChecks(new TestClock(), source);
        var reads = Enumerable.Range(0, 12).Select(_ => checks.EvaluateAsync()).ToArray();
        source.ProbeGate.SetResult();
        await Task.WhenAll(reads);
        Assert.Equal(1, source.ProviderReads);
        Assert.Equal(1, source.ReleaseReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task FailedCollection_ReportsUnavailableWithoutLeakingException_AndOtherChecksContinue()
    {
        var source = new FakeSource
        {
            ProviderFailure = new HttpRequestException("secret-client-key private-authority.internal"),
            Release = new("2026.2", ReleaseNotes)
        };
        using var checks = new OpsSelfChecks(new TestClock(), source);
        var findings = await checks.EvaluateAsync();
        Assert.Contains(findings, finding => finding.Rule == OpsSelfChecks.CollectionRule && finding.Severity == OpsFindingSeverity.Warning);
        Assert.Contains(findings, finding => finding.Rule == OpsSelfChecks.ReleaseRule);
        Assert.DoesNotContain("secret-client-key", JsonSerializer.Serialize(findings), StringComparison.Ordinal);
        Assert.DoesNotContain("private-authority", JsonSerializer.Serialize(findings), StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ConfigurationStoreFailure_ReportsWarningAndRetriesWithoutStoppingOtherChecks()
    {
        var clock = new TestClock();
        var source = new FakeSource
        {
            ProviderFailure = new Npgsql.NpgsqlException("private-store-connection"),
            Release = new("2026.2", ReleaseNotes)
        };
        using var checks = new OpsSelfChecks(clock, source);
        var findings = await checks.EvaluateAsync();
        Assert.Contains(findings, finding => finding.Rule == OpsSelfChecks.CollectionRule);
        Assert.Contains(findings, finding => finding.Rule == OpsSelfChecks.ReleaseRule);
        Assert.DoesNotContain("private-store-connection", JsonSerializer.Serialize(findings), StringComparison.Ordinal);
        source.ProviderFailure = null;
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.DoesNotContain(await checks.EvaluateAsync(), finding => finding.Rule == OpsSelfChecks.CollectionRule);
        Assert.Equal(2, source.ProviderReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CancelledCollection_PropagatesAndDoesNotCacheIncompleteResult()
    {
        var source = new FakeSource { ProviderFailure = new OperationCanceledException() };
        using var checks = new OpsSelfChecks(new TestClock(), source);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checks.EvaluateAsync());
        source.ProviderFailure = null;
        await checks.EvaluateAsync();
        Assert.Equal(2, source.ProviderReads);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task FailedCollection_EvidenceStaysUnavailableUntilSuccessfulRetry()
    {
        var clock = new TestClock();
        var source = new FakeSource { Providers = [new(Guid.NewGuid(), false)] };
        using var checks = new OpsSelfChecks(clock, source);
        var original = await checks.EvaluateWithEvidenceAsync();
        var observed = original.Sources[0].ObservedAt;
        Assert.Equal(OpsSelfChecks.IdentityProviderRule, Assert.Single(original.Findings).Rule);

        source.ProviderFailure = new InvalidOperationException();
        clock.Advance(TimeSpan.FromMinutes(5));
        var failed = await checks.EvaluateWithEvidenceAsync();
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, failed.Sources[0].Completeness);
        Assert.False(EvidencePostureFactory.IsActionable(failed.Sources[0]));
        Assert.Equal(observed, failed.Sources[0].ObservedAt);
        Assert.Equal(observed, failed.Sources[0].LastSuccessfulAt);
        Assert.Equal(OpsSelfChecks.CollectionRule, Assert.Single(failed.Findings).Rule);

        source.ProviderFailure = null;
        source.Providers = [];
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(failed.Sources, (await checks.EvaluateWithEvidenceAsync()).Sources);
        Assert.Equal(2, source.ProviderReads);
        clock.Advance(TimeSpan.FromMinutes(1));
        var recovered = await checks.EvaluateWithEvidenceAsync();
        Assert.Empty(recovered.Findings);
        Assert.True(EvidencePostureFactory.IsActionable(recovered.Sources[0]));
        Assert.Equal(clock.Now, recovered.Sources[0].ObservedAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Release_FailedRead_RetriesWithBackoffAndClearsOnSuccess()
    {
        var clock = new TestClock();
        var source = new FakeSource { ReleaseFailure = new HttpRequestException("feed down"), Release = new("2026.2", ReleaseNotes) };
        using var checks = new OpsSelfChecks(clock, source);
        Assert.Contains(await checks.EvaluateAsync(), finding => finding.Rule == OpsSelfChecks.CollectionRule);
        clock.Advance(TimeSpan.FromMinutes(4));
        await checks.EvaluateAsync();
        Assert.Equal(1, source.ReleaseReads);

        clock.Advance(TimeSpan.FromMinutes(1));
        await checks.EvaluateAsync();
        Assert.Equal(2, source.ReleaseReads);

        source.ReleaseFailure = null;
        clock.Advance(TimeSpan.FromMinutes(9));
        await checks.EvaluateAsync();
        Assert.Equal(2, source.ReleaseReads);
        clock.Advance(TimeSpan.FromMinutes(1));
        var findings = await checks.EvaluateAsync();

        Assert.Equal(3, source.ReleaseReads);
        Assert.DoesNotContain(findings, finding => finding.Rule == OpsSelfChecks.CollectionRule);
        Assert.Contains(findings, finding => finding.Rule == OpsSelfChecks.ReleaseRule);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Release_FailedRead_LogsFailureClassWithoutMessage()
    {
        var logger = Substitute.For<ILogger<OpsSelfChecks>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var source = new FakeSource { ReleaseFailure = new HttpRequestException("token=secret", null, System.Net.HttpStatusCode.ServiceUnavailable) };
        using var checks = new OpsSelfChecks(new TestClock(), source, logger);

        await checks.EvaluateAsync();

        var state = Assert.Single(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log)).GetArguments()[2]!;
        var values = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(state);
        Assert.Contains(new KeyValuePair<string, object?>("Component", "public-release-feed"), values);
        Assert.Contains(new KeyValuePair<string, object?>("FailureClass", "HTTP 503"), values);
        Assert.DoesNotContain("secret", state.ToString(), StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("dns", "HttpRequestException:NameResolutionError")]
    [InlineData("timeout", "timeout")]
    [Operation(Operations.TestInfrastructure)]
    public void DescribeFailure_NamesClassOnly(string kind, string expected)
    {
        Exception exception = kind == "dns"
            ? new HttpRequestException(HttpRequestError.NameResolutionError, "private-host.internal")
            : new HttpRequestException("private-host.internal", new TimeoutException());
        Assert.Equal(expected, OpsSelfChecks.DescribeFailure(exception));
    }

    [UnitTheory]
    [InlineData(1, 0, "Operations email not confirmed: alerts are going nowhere")]
    [InlineData(0, 0, "No operations email: alerts are going nowhere")]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertSubscription_NobodyConfirmed_RaisesCriticalFinding(int pending, int confirmed, string title)
    {
        var source = new FakeSource { MonitorsAlertSubscription = true, AlertSubscription = new(pending, confirmed) };
        using var checks = new OpsSelfChecks(new TestClock(), source);

        var finding = Assert.Single(await checks.EvaluateAsync());

        Assert.Equal(OpsSelfChecks.AlertSubscriptionRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Equal(title, finding.Title);
        Assert.Contains("reach nobody", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertSubscription_ConfirmedOrUnreadable_ProducesNoFinding()
    {
        var source = new FakeSource { MonitorsAlertSubscription = true, AlertSubscription = new(1, 1) };
        var clock = new TestClock();
        using var checks = new OpsSelfChecks(clock, source);
        Assert.Empty(await checks.EvaluateAsync());

        source.AlertSubscription = null;
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertSubscription_BecomesUnreadable_KeepsFindingAndReportsSourceUnavailable()
    {
        var source = new FakeSource { MonitorsAlertSubscription = true, AlertSubscription = new(1, 0) };
        var clock = new TestClock();
        using var checks = new OpsSelfChecks(clock, source);
        Assert.Single(await checks.EvaluateAsync());

        source.AlertSubscription = null;
        clock.Advance(TimeSpan.FromMinutes(5));
        var evaluation = await checks.EvaluateWithEvidenceAsync();

        Assert.Equal(OpsSelfChecks.AlertSubscriptionRule, Assert.Single(evaluation.Findings).Rule);
        var evidence = Assert.Single(evaluation.Sources, item => item.SourceId.EndsWith("alert-subscription", StringComparison.Ordinal));
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, evidence.Completeness);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertSubscription_NotMonitored_PublishesNoEvidenceSource()
    {
        var source = new FakeSource { AlertSubscription = new(1, 0) };
        using var checks = new OpsSelfChecks(new TestClock(), source);

        var evaluation = await checks.EvaluateWithEvidenceAsync();

        Assert.Empty(evaluation.Findings);
        Assert.DoesNotContain(evaluation.Sources, item => item.SourceId.EndsWith("alert-subscription", StringComparison.Ordinal));
    }

    private static AuthenticationFailureLimiter CreateSignInLimiter(TestClock clock, int threshold, TimeSpan blockDuration)
        => new(
            Options.Create(new AuthenticationFailureLimiterOptions
            {
                Threshold = threshold,
                Window = TimeSpan.FromMinutes(15),
                BlockDuration = blockDuration,
            }),
            clock,
            NullLogger<AuthenticationFailureLimiter>.Instance);

    private static void RecordFailedSignIns(AuthenticationFailureLimiter limiter, string source, int count)
    {
        for (var attempt = 0; attempt < count; attempt++)
        {
            var key = new AuthenticationAttemptKey(source, attempt + 1);
            Assert.True(limiter.TryBeginAttempt(key).Admitted);
            limiter.EndAttempt(key, AuthenticationAttemptOutcome.Failed);
        }
    }

    private sealed class SignInOnlySource(IOpsSelfCheckSource inner) : IOpsSelfCheckSource
    {
        public bool HasManagedKey => false;
        public Task<bool> ReadManagedKeyHealthAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public string CurrentVersion => "2026.1";
        public Task<IReadOnlyList<OpsIdentityProviderHealth>> ReadIdentityProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<OpsIdentityProviderHealth>>([]);
        public Task<OpsPublishedRelease?> ReadLatestReleaseAsync(CancellationToken cancellationToken)
            => Task.FromResult<OpsPublishedRelease?>(null);
        public bool MonitorsAlertSubscription => false;
        public Task<AlertSubscriptionHealth?> ReadAlertSubscriptionAsync(CancellationToken cancellationToken)
            => Task.FromResult<AlertSubscriptionHealth?>(null);
        public bool MonitorsObjectStorage => false;
        public Task<bool> ReadObjectStorageReachableAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public bool MonitorsSignInFailures => inner.MonitorsSignInFailures;
        public Task<int> ReadActiveSignInLockoutCountAsync(CancellationToken cancellationToken)
            => inner.ReadActiveSignInLockoutCountAsync(cancellationToken);
    }

    private static readonly Uri ReleaseNotes = new("https://github.com/honua-io/honua-server/releases/tag/v2026.2");

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = new(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan interval) => Now += interval;
    }

    private sealed class FakeSource : IOpsSelfCheckSource
    {
        public bool HasManagedKey { get; init; }
        public bool KeyOnline { get; set; } = true;
        public int KeyReads { get; private set; }

        public Task<bool> ReadManagedKeyHealthAsync(CancellationToken cancellationToken)
        {
            KeyReads++;
            return Task.FromResult(KeyOnline);
        }

        public string CurrentVersion { get; init; } = "2026.1";
        public IReadOnlyList<OpsIdentityProviderHealth> Providers { get; set; } = [];
        public OpsPublishedRelease? Release { get; set; }
        public Exception? ProviderFailure { get; set; }
        public Exception? ReleaseFailure { get; set; }
        public TaskCompletionSource? ProbeGate { get; init; }
        public int ProviderReads { get; private set; }
        public int ReleaseReads { get; private set; }

        public async Task<IReadOnlyList<OpsIdentityProviderHealth>> ReadIdentityProvidersAsync(CancellationToken cancellationToken)
        {
            ProviderReads++;
            if (ProbeGate is not null)
            {
                await ProbeGate.Task.WaitAsync(cancellationToken);
            }
            if (ProviderFailure is not null)
            {
                throw ProviderFailure;
            }
            return Providers;
        }

        public Task<OpsPublishedRelease?> ReadLatestReleaseAsync(CancellationToken cancellationToken)
        {
            ReleaseReads++;
            return ReleaseFailure is null ? Task.FromResult(Release) : Task.FromException<OpsPublishedRelease?>(ReleaseFailure);
        }

        public bool MonitorsAlertSubscription { get; init; }
        public AlertSubscriptionHealth? AlertSubscription { get; set; }

        public Task<AlertSubscriptionHealth?> ReadAlertSubscriptionAsync(CancellationToken cancellationToken)
            => Task.FromResult(AlertSubscription);

        public bool MonitorsTemporaryStorage { get; init; }
        public IReadOnlyList<string> UnusableTemporaryStorageSettings { get; set; } = [];

        public IReadOnlyList<string> ReadUnusableTemporaryStorageSettings() => UnusableTemporaryStorageSettings;

        public bool MonitorsObjectStorage { get; init; }
        public bool ObjectStorageReachable { get; set; } = true;

        public Task<bool> ReadObjectStorageReachableAsync(CancellationToken cancellationToken)
            => Task.FromResult(ObjectStorageReachable);

        public bool MonitorsAlertDeliveryHealth { get; init; }
        public AlertDeliveryHealthSnapshot? AlertDeliveryHealth { get; set; }

        public AlertDeliveryHealthSnapshot? ReadAlertDeliveryHealth() => AlertDeliveryHealth;

        public bool MonitorsAlertDeliverySinks { get; init; }
        public IReadOnlyList<AlertSinkSelfCheckResult> AlertDeliverySinks { get; set; } = [];

        public Task<IReadOnlyList<AlertSinkSelfCheckResult>> ReadAlertDeliverySinksAsync(CancellationToken cancellationToken)
            => Task.FromResult(AlertDeliverySinks);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDeliveryHealth_EscalatesFromWarningToCriticalAndClearsOnRecovery()
    {
        var clock = new TestClock();
        var tracker = new AlertDeliveryOutcomeTracker(clock, windowSize: 3, unhealthyThreshold: 3);
        var source = new FakeSource { MonitorsAlertDeliveryHealth = true };
        using var checks = new OpsSelfChecks(clock, source);

        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow(), "transient 503");
        source.AlertDeliveryHealth = tracker.GetSnapshot();
        var warning = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.AlertDeliveryDegradedRule, warning.Rule);
        Assert.Equal(OpsFindingSeverity.Warning, warning.Severity);

        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow().AddSeconds(10), "503");
        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow().AddSeconds(20), "503");
        source.AlertDeliveryHealth = tracker.GetSnapshot();
        clock.Advance(TimeSpan.FromMinutes(1));
        var critical = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.AlertDeliveryDegradedRule, critical.Rule);
        Assert.Equal(OpsFindingSeverity.Critical, critical.Severity);

        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow());
        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow().AddSeconds(1));
        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow().AddSeconds(2));
        source.AlertDeliveryHealth = tracker.GetSnapshot();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDeliverySinks_MisconfiguredSinkReportsCriticalAndClearsWhenHealthy()
    {
        var clock = new TestClock();
        var source = new FakeSource
        {
            MonitorsAlertDeliverySinks = true,
            AlertDeliverySinks = [new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Misconfigured, "AWS SNS topic ARN is missing or invalid.")],
        };
        using var checks = new OpsSelfChecks(clock, source);

        var finding = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(OpsSelfChecks.AlertSinkUnhealthyRule, finding.Rule);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("AwsSns", finding.Title, StringComparison.Ordinal);

        source.AlertDeliverySinks = [new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Healthy, "SNS topic is reachable.")];
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(await checks.EvaluateAsync());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AlertDeliverySinks_ReadAccessLostWhileMisconfigured_KeepsTheFindingUntilADelivery()
    {
        var clock = new TestClock();
        var tracker = new AlertDeliveryOutcomeTracker(clock);
        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow().AddMinutes(-1));
        var source = new FakeSource
        {
            MonitorsAlertDeliverySinks = true,
            AlertDeliverySinks = [new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Misconfigured, "Configured SNS topic was not found.")],
            AlertDeliveryHealth = tracker.GetSnapshot(),
        };
        using var checks = new OpsSelfChecks(clock, source);
        var open = Assert.Single(await checks.EvaluateAsync());

        source.AlertDeliverySinks = [new AlertSinkSelfCheckResult(AlertChannelType.AwsSns, AlertSinkCheckStatus.Unauthorized, "SNS topic probe was denied.")];
        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(open, Assert.Single(await checks.EvaluateAsync()));

        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow(), "503");
        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow(), "503");
        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow());
        source.AlertDeliveryHealth = tracker.GetSnapshot();
        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.DoesNotContain(await checks.EvaluateAsync(), finding => finding.Rule == OpsSelfChecks.AlertSinkUnhealthyRule);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AlertDeliveryOutcomeTracker_RetryThatSucceeds_ClearsASingleFailedAttempt()
    {
        var clock = new TestClock();
        var tracker = new AlertDeliveryOutcomeTracker(clock);

        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow(), "503");
        Assert.Equal(AlertDeliverySinkHealthStatus.Degraded, StatusOf(tracker));
        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow());

        Assert.Equal(AlertDeliverySinkHealthStatus.Healthy, StatusOf(tracker));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AlertDeliveryOutcomeTracker_RepeatedFailuresBetweenSuccesses_AreDegradedForAnHour()
    {
        var clock = new TestClock();
        var tracker = new AlertDeliveryOutcomeTracker(clock);
        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow(), "503");
        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow());
        tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow(), "503");
        tracker.RecordSuccess(AlertChannelType.AwsSns, clock.GetUtcNow());
        Assert.Equal(AlertDeliverySinkHealthStatus.Degraded, StatusOf(tracker));

        clock.Advance(AlertDeliveryOutcomeTracker.RecentOutcomeAge);

        Assert.Equal(AlertDeliverySinkHealthStatus.Healthy, StatusOf(tracker));
        Assert.Equal(0, tracker.GetSnapshot().RecentFailureCount);
    }

    [UnitTheory]
    [InlineData(1, AlertDeliverySinkHealthStatus.Unknown)]
    [InlineData(AlertDeliveryOutcomeTracker.DefaultUnhealthyConsecutiveFailures, AlertDeliverySinkHealthStatus.Unhealthy)]
    [Operation(Operations.TestInfrastructure)]
    public void AlertDeliveryOutcomeTracker_NoDeliveryAfterFailures_KeepsOnlyAPersistentFailure(
        int failures, AlertDeliverySinkHealthStatus expected)
    {
        var clock = new TestClock();
        var tracker = new AlertDeliveryOutcomeTracker(clock);
        for (var attempt = 0; attempt < failures; attempt++)
        {
            tracker.RecordFailure(AlertChannelType.AwsSns, clock.GetUtcNow(), "503");
        }

        clock.Advance(TimeSpan.FromDays(1));

        Assert.Equal(expected, StatusOf(tracker));
    }

    private static AlertDeliverySinkHealthStatus StatusOf(AlertDeliveryOutcomeTracker tracker)
        => Assert.Single(tracker.GetSnapshot().Channels).Status;

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AlertDeliveryOutcomeTracker_BoundsWindowAndSanitizesErrorDetails()
    {
        var clock = new TestClock();
        var tracker = new AlertDeliveryOutcomeTracker(clock, windowSize: 2, unhealthyThreshold: 2);
        var now = clock.GetUtcNow();

        tracker.RecordFailure(AlertChannelType.AwsSns, now, "secret-token-value https://internal.example.com");
        tracker.RecordSuccess(AlertChannelType.AwsSns, now.AddSeconds(1));
        tracker.RecordSuccess(AlertChannelType.AwsSns, now.AddSeconds(2));

        var channel = Assert.Single(tracker.GetSnapshot().Channels);
        Assert.Equal(AlertDeliverySinkHealthStatus.Healthy, channel.Status);
        Assert.Equal(2, channel.RecentSuccessCount);
        Assert.Equal(0, channel.RecentFailureCount);
        Assert.Equal(0, channel.ConsecutiveFailureCount);
        Assert.Equal(AlertDeliveryErrorSummaries.Failed, channel.LastFailureSummary);
        Assert.DoesNotContain("secret-token-value", channel.LastFailureSummary, StringComparison.Ordinal);
        Assert.Equal(now, channel.LastFailureAt);
        Assert.Equal(now.AddSeconds(2), channel.LastSuccessAt);
    }
}
