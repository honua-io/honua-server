// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Features;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Processes;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.OgcApiProcesses)]
public sealed class OgcProcessesDurableRuntimeTests
{
    private const string PointWkbBase64 = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string OutputGeoJson = """{"type":"FeatureCollection","features":[]}""";
    private static readonly string OutputArtifactUri = "data:application/geo+json;base64," +
        Convert.ToBase64String(Encoding.UTF8.GetBytes(OutputGeoJson));

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    public async Task Execute_FirstSliceVectorProcess_CompletesAndReturnsDurableResultEvidence()
    {
        // The production geometry.buffer executor is registered by
        // AddGeoprocessing; this test exercises the durable-runtime
        // protocol projection independently of the buffer implementation,
        // so swap in a deterministic fixture executor instead.
        var fixture = PostgresJobHost.Create()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IJobExecutor>();
                services.AddSingleton<IJobExecutor, SuccessfulOgcVectorProcessExecutor>();
            });

        await PostgresJobHost.StartAsync(fixture);
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(30);

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                "/ogc/processes/processes/geometry.buffer/execution");
            request.Headers.Add("Prefer", "respond-async");
            request.Content = new StringContent(
                "{\"response\":\"document\",\"inputs\":{\"wkb\":\"" +
                PointWkbBase64 +
                "\",\"srid\":4326,\"distance\":25.5}}",
                Encoding.UTF8,
                "application/json");

            using var submit = await client.SendAsync(request);
            submit.StatusCode.Should().Be(HttpStatusCode.Created);
            submit.Headers.Location.Should().NotBeNull();
            submit.Headers.TryGetValues("Preference-Applied", out var applied).Should().BeTrue();
            applied.Should().Contain("respond-async");

            using var submitDoc = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
            var jobId = submitDoc.RootElement.GetProperty("jobID").GetString();
            jobId.Should().NotBeNullOrWhiteSpace();

            using var terminalStatus = await PollUntilSucceededAsync(client, jobId!);
            terminalStatus.RootElement.GetProperty("links").EnumerateArray().Should().Contain(link =>
                link.GetProperty("rel").GetString() == "http://www.opengis.net/def/rel/ogc/1.0/results" &&
                link.GetProperty("href").GetString()!.EndsWith(
                    $"/ogc/processes/jobs/{jobId}/results",
                    StringComparison.Ordinal));

            using var result = await client.GetAsync($"/ogc/processes/jobs/{jobId}/results");
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            using var resultDoc = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            var output = resultDoc.RootElement.GetProperty("outputFeatureLayer");
            output.TryGetProperty("href", out _).Should().BeFalse();
            output.GetProperty("value").GetRawText().Should().Be(OutputGeoJson);
            output.GetProperty("mediaType").GetString().Should().Be("application/geo+json");

            var jobStore = fixture.GetService<IExecutionJobStore>();
            var durableJob = await jobStore.GetAsync(jobId!);
            durableJob.Should().NotBeNull();
            durableJob!.Status.Should().Be(ExecutionJobStatus.Succeeded);
            durableJob.Spec.Parameters.Should().Contain(
                new KeyValuePair<string, string>("submittedVia", "OGC-API-Processes"));
            durableJob.Spec.Parameters.Should().Contain(
                new KeyValuePair<string, string>("protocolProcessId", "geometry.buffer"));
            durableJob.Spec.Parameters.Should().Contain(
                new KeyValuePair<string, string>("process.output.0", "outputFeatureLayer"));

            var resultStore = fixture.GetService<IGeoprocessingResultPackageStore>();
            var package = await resultStore.GetAsync(jobId!);
            package.Should().NotBeNull();
            package!.Artifacts.Should().ContainSingle(artifact =>
                artifact.ArtifactId == $"{jobId}:artifact:1" &&
                artifact.Kind == ArtifactKind.FeatureLayer &&
                artifact.Label == "outputFeatureLayer" &&
                artifact.Uri == OutputArtifactUri);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    public async Task GetResults_WhenFeatureStreamReadFails_ReturnsGeneric500AndLogsJobIdAndException()
    {
        var logCapture = new CapturedLogProvider();
        var fixture = PostgresJobHost.Create()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IJobExecutor>();
                services.AddSingleton<IJobExecutor, FeatureStreamReferenceExecutor>();
                services.RemoveAll<IGeoprocessingFeatureStreamReader>();
                services.AddSingleton<IGeoprocessingFeatureStreamReader, FailingFeatureStreamReader>();
                services.AddSingleton<ILoggerProvider>(logCapture);
            });

        await PostgresJobHost.StartAsync(fixture);
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(30);

            var jobId = await SubmitAsyncBufferJobAsync(client);
            using var terminalStatus = await PollUntilSucceededAsync(client, jobId);

            using var result = await client.GetAsync($"/ogc/processes/jobs/{jobId}/results");
            var body = await result.Content.ReadAsStringAsync();

            result.StatusCode.Should().Be(HttpStatusCode.InternalServerError, body);
            body.Should().Contain("The feature stream output is unavailable.");
            body.Should().NotContain("secret-stream-path");
            logCapture.Entries.Should().Contain(entry =>
                entry.Level is LogLevel.Error or LogLevel.Warning
                && entry.Message.Contains(jobId, StringComparison.Ordinal)
                && entry.Exception is IOException);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<string> SubmitAsyncBufferJobAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/ogc/processes/processes/geometry.buffer/execution");
        request.Headers.Add("Prefer", "respond-async");
        request.Content = new StringContent(
            "{\"response\":\"document\",\"inputs\":{\"wkb\":\"" +
            PointWkbBase64 +
            "\",\"srid\":4326,\"distance\":25.5}}",
            Encoding.UTF8,
            "application/json");

        using var submit = await client.SendAsync(request);
        submit.StatusCode.Should().Be(HttpStatusCode.Created);
        using var submitDoc = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
        var jobId = submitDoc.RootElement.GetProperty("jobID").GetString();
        jobId.Should().NotBeNullOrWhiteSpace();
        return jobId!;
    }

    private static async Task<JsonDocument> PollUntilSucceededAsync(HttpClient client, string jobId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/ogc/processes/jobs/{jobId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var status = doc.RootElement.GetProperty("status").GetString();
            if (status == "successful")
            {
                response.Headers.GetValues("Honua-Job-Store").Should().Equal("postgresql");
                return JsonDocument.Parse(body);
            }

            status.Should().NotBe("failed", "the configured durable runtime should complete the bounded test job");
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        throw new TimeoutException($"Timed out waiting for OGC process job '{jobId}' to succeed.");
    }

    private sealed class SuccessfulOgcVectorProcessExecutor : IJobExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

        public async Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job,
            IJobExecutionContext context,
            CancellationToken cancellationToken)
        {
            await context.ReportProgressAsync(75, "Producing OGC vector process test output", cancellationToken);
            await context.PublishArtifactAsync(OutputArtifactUri, cancellationToken);
            return JobExecutionResult.Succeeded();
        }
    }

    private sealed class FeatureStreamReferenceExecutor : IJobExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

        public async Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job,
            IJobExecutionContext context,
            CancellationToken cancellationToken)
        {
            var streamReference = new DurableFeatureStream
            {
                JobId = job.OperationId,
                Attempt = 1,
                ObjectKey = "streams/missing.ndjson",
                StoreReference = "test-store",
                Provider = CloudStorageProvider.Local,
                Count = 1,
                Bytes = 64,
                Sha256 = new string('a', 64)
            }.Serialize();

            await context.PublishArtifactAsync(streamReference, cancellationToken);
            return JobExecutionResult.Succeeded();
        }
    }

    private sealed class FailingFeatureStreamReader : IGeoprocessingFeatureStreamReader
    {
        public IAsyncEnumerable<IFeature> ReadAsync(
            string reference,
            ExecutionJobRecord authorizedJob,
            long maximumBytes,
            CancellationToken cancellationToken)
            => new FailingAsyncEnumerable<IFeature>();

        public IAsyncEnumerable<VerifiedFeatureRow> ReadRowsAsync(
            string reference,
            ExecutionJobRecord authorizedJob,
            long maximumBytes,
            CancellationToken cancellationToken)
            => new FailingAsyncEnumerable<VerifiedFeatureRow>();
    }

    private sealed class FailingAsyncEnumerable<T> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        public T Current => throw new InvalidOperationException();

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
            => ValueTask.FromException<bool>(new IOException("secret-stream-path /var/lib/honua/missing.ndjson"));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record CapturedLogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturedLogProvider : ILoggerProvider
    {
        public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturedLogger(Entries);

        public void Dispose()
        {
        }

        private sealed class CapturedLogger(ConcurrentQueue<CapturedLogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Enqueue(new CapturedLogEntry(logLevel, formatter(state, exception), exception));
        }
    }
}
