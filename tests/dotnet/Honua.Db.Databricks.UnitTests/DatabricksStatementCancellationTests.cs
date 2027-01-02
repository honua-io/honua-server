// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Microsoft.Extensions.Options;

namespace Honua.Db.Databricks.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class DatabricksStatementCancellationTests
{
    [Fact]
    public async Task ExecuteAsync_RunningUntilTimeout_CancelsTheStatement()
    {
        var handler = new RunningStatementHandler();
        var client = CreateClient(handler, commandTimeoutSeconds: 1);

        var act = () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None);

        await Assert.ThrowsAsync<TimeoutException>(act);
        Assert.Contains(handler.Requests, request =>
            request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.EndsWith("/api/2.0/sql/statements/stmt-1/cancel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_RequestAbortedAfterSubmit_CancelsTheStatement()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new RunningStatementHandler(cancellation);
        var client = CreateClient(handler, commandTimeoutSeconds: 30);

        var act = () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
        Assert.Contains(handler.Requests, request =>
            request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.EndsWith("/api/2.0/sql/statements/stmt-1/cancel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_DefaultTimeoutAbortedDuringWait_SubmitsWithoutLongWaitAndCancelsById()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new WaitAwareSubmitHandler(cancellation);
        var client = CreateClient(handler, commandTimeoutSeconds: 120);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), cancellation.Token));

        Assert.Contains(handler.Requests, request =>
            request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.EndsWith("/api/2.0/sql/statements/stmt-async/cancel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_CancelOnWaitCanceledResponse_ThrowsTimeoutException()
    {
        var handler = new CancelOnWaitResponseHandler();
        var client = CreateClient(handler, commandTimeoutSeconds: 5);

        await Assert.ThrowsAsync<TimeoutException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Equal("CANCEL", handler.SubmittedOnWaitTimeout);
    }

    [Fact]
    public async Task ExecuteAsync_ExternalCanceledWithoutCancelOnWait_ThrowsInvalidOperationException()
    {
        var handler = new CancelOnWaitResponseHandler();
        var client = CreateClient(handler, commandTimeoutSeconds: 120);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ExecuteAsync(DatabricksSqlStatement.WithoutParameters("SELECT 1"), CancellationToken.None));

        Assert.Null(handler.SubmittedOnWaitTimeout);
    }

    private static DatabricksStatementClient CreateClient(HttpMessageHandler handler, int commandTimeoutSeconds)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://example.cloud.databricks.com") };
        var options = Options.Create(new DatabricksOptions
        {
            Host = "https://example.cloud.databricks.com",
            WarehouseId = "wh123",
            Token = "secret-token",
            CommandTimeoutSeconds = commandTimeoutSeconds,
            PollIntervalMilliseconds = 20,
        });
        return new DatabricksStatementClient(httpClient, options);
    }

    private sealed class RunningStatementHandler : HttpMessageHandler
    {
        private readonly CancellationTokenSource? _abortAfterSubmit;

        public RunningStatementHandler(CancellationTokenSource? abortAfterSubmit = null)
        {
            _abortAfterSubmit = abortAfterSubmit;
        }

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (_abortAfterSubmit is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri?.AbsolutePath.Contains("/statements/stmt-1", StringComparison.Ordinal) == true)
            {
                _abortAfterSubmit.Cancel();
            }

            var content = new StringContent("""{"statement_id":"stmt-1","status":{"state":"RUNNING"}}""");
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class WaitAwareSubmitHandler(CancellationTokenSource callerCts) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath.EndsWith("/statements/", StringComparison.Ordinal) == true)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var waitTimeout = doc.RootElement.GetProperty("wait_timeout").GetString();
                if (!string.Equals(waitTimeout, "0s", StringComparison.Ordinal))
                {
                    callerCts.CancelAfter(TimeSpan.FromMilliseconds(50));
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }

                var submitContent = new StringContent("""{"statement_id":"stmt-async","status":{"state":"RUNNING"}}""");
                submitContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = submitContent };
            }

            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.Contains("/statements/stmt-async", StringComparison.Ordinal) == true)
            {
                callerCts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var content = new StringContent("""{"statement_id":"stmt-async","status":{"state":"CANCELED"}}""");
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class CancelOnWaitResponseHandler : HttpMessageHandler
    {
        public string? SubmittedOnWaitTimeout { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("on_wait_timeout", out var prop))
                {
                    SubmittedOnWaitTimeout = prop.GetString();
                }
            }

            var content = new StringContent("""{"statement_id":"stmt-cancel","status":{"state":"CANCELED"}}""");
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
