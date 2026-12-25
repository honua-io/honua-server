// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Infrastructure.Monitoring;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class SupportTelemetryPushTests
{
    private sealed class CapturedRequest
    {
        public required HttpMethod Method { get; init; }
        public Uri? RequestUri { get; init; }
        public string? AuthorizationScheme { get; init; }
        public string? AuthorizationParameter { get; init; }
        public required string Body { get; init; }
    }

    private sealed class RecordingHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add(new CapturedRequest
            {
                Method = request.Method,
                RequestUri = request.RequestUri,
                AuthorizationScheme = request.Headers.Authorization?.Scheme,
                AuthorizationParameter = request.Headers.Authorization?.Parameter,
                Body = body,
            });
            return new HttpResponseMessage(statusCode);
        }
    }

    private sealed class FixedOptionsMonitor(SupportTelemetryPushOptions options) : IOptionsMonitor<SupportTelemetryPushOptions>
    {
        public SupportTelemetryPushOptions CurrentValue => options;

        public SupportTelemetryPushOptions Get(string? name) => options;

        public IDisposable? OnChange(Action<SupportTelemetryPushOptions, string?> listener) => null;
    }

    private sealed class FakeInstanceIdentity(
        string instanceId,
        string source = ServerInstanceIdentitySources.Configuration) : IServerInstanceIdentity
    {
        public string InstanceId { get; } = instanceId;
        public string Source => source;
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    }

    private sealed class FakeReadinessCheck : IReadinessCheckService
    {
        private readonly ReadinessResult _result;

        private FakeReadinessCheck(ReadinessResult result) => _result = result;

        public static FakeReadinessCheck Ready() => new(ReadinessResult.Ready());

        public static FakeReadinessCheck NotReady() => new(new ReadinessResult
        {
            IsReady = false,
            StatusCode = 503,
            Message = "Not ready",
        });

        public Task<ReadinessResult> CheckReadinessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_result);
    }

    private sealed class FakeHttpMetricsProvider : IHttpRequestMetricsSnapshotProvider
    {
        public HttpRequestMetricsSnapshot GetHttpRequestMetricsSnapshot() => new()
        {
            TotalRequests = 100,
            TotalServerErrors = 5,
            TotalClientErrors = 2,
            ActiveRequests = 1,
            AvgDurationMs = 110.0,
            MaxDurationMs = 950.0,
            P95DurationMs = 420.5,
            SlowRequestCount = 3,
            SlowRequestThresholdMs = 500.0,
        };
    }

    private sealed class FakeDatabaseMetricsProvider : IDatabasePerformanceMetricsProvider
    {
        public DatabasePerformanceMetricsSnapshot GetMetrics() => new()
        {
            CacheHitRate = 0.92,
            CacheHits = 920,
            CacheMisses = 80,
        };
    }

    private sealed class FakeOpsFindingsService(IReadOnlyList<OpsFinding> findings) : IOpsFindingsService
    {
        public Task<IReadOnlyList<OpsFinding>> EvaluateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(findings);

        public Task<OpsFindingProposalResult> ProposeAsync(
            string findingId,
            string? rootProvisioningOperationId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingOpsFindingsService : IOpsFindingsService
    {
        public Task<IReadOnlyList<OpsFinding>> EvaluateAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated DB outage during findings evaluation");

        public Task<OpsFindingProposalResult> ProposeAsync(
            string findingId,
            string? rootProvisioningOperationId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
