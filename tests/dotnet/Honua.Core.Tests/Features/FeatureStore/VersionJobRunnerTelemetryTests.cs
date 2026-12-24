// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class VersionJobRunnerTelemetryTests
{
    [UnitTest]
    public async Task StartPostAsync_WithAmbientCallerActivity_EmitsRootSpanLinkedToCaller()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IVersionManager>(new FakeVersionManager());
        await using var provider = services.BuildServiceProvider();

        var runner = new VersionJobRunner(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new InMemoryVersionJobStore(),
            NullLogger<VersionJobRunner>.Instance);

        var versionId = Guid.NewGuid();
        var unrelatedVersionId = Guid.NewGuid();
        using var jobSpans = new VersionJobSpans();
        await runner.StartPostAsync("svc", unrelatedVersionId);
        await jobSpans.StoppedAsync(unrelatedVersionId);

        using var callerSource = new ActivitySource("Test.VersionJobRunner.Caller");
        using var callerListener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Test.VersionJobRunner.Caller",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(callerListener);

        ActivityContext callerContext;
        using (var callerActivity = callerSource.StartActivity("http.request"))
        {
            callerActivity.Should().NotBeNull();
            callerContext = callerActivity!.Context;

            // Simulate the HTTP request completing (and its activity ending) while the
            // fire-and-forget job keeps running in the background.
            await runner.StartPostAsync("svc", versionId);
        }

        var jobActivity = await jobSpans.StoppedAsync(versionId);

        jobActivity.Parent.Should().BeNull(
            "the job runs after the caller's request activity ends and must not be an implicit child of it");
        jobActivity.ParentSpanId.Should().NotBe(callerContext.SpanId);
        jobActivity.Links.Should().ContainSingle(link =>
            link.Context.TraceId == callerContext.TraceId && link.Context.SpanId == callerContext.SpanId);
    }

    private sealed class VersionJobSpans : IDisposable
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Activity>> _stoppedByVersion = new();
        private readonly ActivityListener _listener;

        public VersionJobSpans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "Honua",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.GetTagItem("honua.version.id") is string versionId)
                    {
                        Stopped(versionId).TrySetResult(activity);
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Task<Activity> StoppedAsync(Guid versionId) =>
            Stopped(versionId.ToString()).Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void Dispose() => _listener.Dispose();

        private TaskCompletionSource<Activity> Stopped(string versionId) =>
            _stoppedByVersion.GetOrAdd(versionId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class FakeVersionManager : IVersionManager
    {
        public bool SupportsVersioning => true;

        public Task<GdbVersion> CreateAsync(CreateVersionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(Guid versionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GdbVersion?> AlterAsync(AlterVersionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GdbVersion>> ListAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionContext?> ResolveAsync(string? gdbVersion, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionContext?> ResolveAsync(string? gdbVersion, string? callerOwner, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GdbVersion?> ResolveVisibleAsync(VersionIdentityLookup lookup, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionReconcileResult> ReconcileAsync(
            Guid versionId,
            VersionReconcilePolicy policy = VersionReconcilePolicy.None,
            VersionConflictDetection detection = VersionConflictDetection.ByAttribute,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<VersionReconcileConflict>> GetPendingConflictsAsync(
            Guid versionId, IReadOnlyCollection<int>? layerIds = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionConflictResolutionResult> ResolveConflictsAsync(
            Guid versionId,
            IReadOnlyList<VersionConflictResolution> resolutions,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionPostResult> PostAsync(Guid versionId, CancellationToken cancellationToken = default)
            => Task.FromResult(new VersionPostResult(Posted: true, AppliedChanges: 3, ServerGeneration: 1, BlockedByConflicts: false));

        public Task<VersionPostResult> PostRowsAsync(VersionPostRowsRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionDifferencesResult> GetDifferencesAsync(
            VersionDifferencesRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionRestoreRowsResult> RestoreRowsAsync(
            VersionRestoreRowsRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionSessionInfo> StartSessionAsync(
            VersionSessionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> StopSessionAsync(
            VersionStopSessionRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<VersionSessionInfo>> GetActiveSessionsAsync(
            Guid versionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VersionPurgeLockResult> PurgeLockAsync(
            VersionPurgeLockRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
