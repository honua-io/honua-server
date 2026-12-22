// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Geoprocessing.Cli.Publish;
using Xunit;

namespace Honua.Geoprocessing.Cli.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class WorkflowPackagePublishClientTests
{
    private const string PackageJson = """{"packageId":"my-flow","name":"My Flow","graph":{"schemaVersion":"workflow-package.v1","nodes":[]},"createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z"}""";
    private const string VersionJson = """{"packageId":"my-flow","version":3,"schemaVersion":"workflow-package.v1","packageHash":"abc123","graph":{"schemaVersion":"workflow-package.v1","nodes":[]},"validation":{"isValid":true},"createdAt":"2026-01-01T00:00:00Z"}""";
    private const string ValidationJson = """{"isValid":true,"packageHash":"abc123"}""";
    private const string DryRunJson = """{"validation":{"isValid":true},"estimatedDurationSeconds":5,"estimatedCostWeight":1.5,"packageHash":"abc123"}""";
    private const string PublicationJson = """{"publicationId":"pub-1","packageId":"my-flow","packageVersion":3,"packageHash":"abc123","target":"ProcessEndpoint","eligibility":{"isValid":true},"createdAt":"2026-01-01T00:00:00Z"}""";

    private static SaveWorkflowPackageRequestDto SampleRequest()
        => new()
        {
            PackageId = "my-flow",
            Name = "My Flow",
            Graph = new WorkflowGraph { Nodes = [] }
        };

    private static (WorkflowPackagePublishClient Client, RecordingHttpMessageHandler Handler) CreateClient(
        Action<RecordingHttpMessageHandler> configure,
        string? apiKey = "secret-key",
        string? bearer = null)
    {
        var handler = new RecordingHttpMessageHandler();
        configure(handler);
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080") };
        return (new WorkflowPackagePublishClient(http, apiKey, bearer), handler);
    }

    [Fact]
    public async Task SaveVersionAndPublish_WithoutPublish_CallsSaveThenVersionThenValidate()
    {
        var (client, handler) = CreateClient(h => h
            .RespondCreated("/workflow-packages", PackageJson)
            .RespondCreated("/versions", VersionJson)
            .RespondOk("/validate", ValidationJson));

        var result = await client.SaveVersionAndPublishAsync(
            SampleRequest(), validate: true, dryRun: false, publish: false, publishRequest: null);

        // Exact call sequence: save -> create version -> validate.
        Assert.Collection(
            handler.Requests,
            r => Assert.Equal(("POST", "/api/v1/console/workflow-packages"), (r.Method, r.Path)),
            r => Assert.Equal(("POST", "/api/v1/console/workflow-packages/my-flow/versions"), (r.Method, r.Path)),
            r => Assert.Equal(("POST", "/api/v1/console/workflow-packages/my-flow/versions/3/validate"), (r.Method, r.Path)));

        Assert.Equal("my-flow", result.Package.PackageId);
        Assert.Equal(3, result.Version!.Version);
        Assert.Equal("abc123", result.Version.PackageHash);
        Assert.True(result.Validation!.IsValid);
        Assert.Null(result.Publication);
    }

    [Fact]
    public async Task DryRunOnly_DoesNotCallPublishEndpoint()
    {
        var (client, handler) = CreateClient(h => h
            .RespondCreated("/workflow-packages", PackageJson)
            .RespondCreated("/versions", VersionJson)
            .RespondOk("/validate", ValidationJson)
            .RespondOk("/dry-run", DryRunJson));

        var result = await client.DryRunOnlyAsync(SampleRequest());

        Assert.NotNull(result.Validation);
        Assert.NotNull(result.DryRun);
        Assert.Null(result.Publication);
        // No request path ends with /publish.
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/publish", StringComparison.Ordinal));
        // Dry-run endpoint WAS hit.
        Assert.Contains(handler.Requests, r => r.Path.EndsWith("/dry-run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SaveVersionAndPublish_WithPublish_CallsPublishEndpointLast()
    {
        var (client, handler) = CreateClient(h => h
            .RespondCreated("/workflow-packages", PackageJson)
            .RespondCreated("/versions", VersionJson)
            .RespondOk("/validate", ValidationJson)
            .RespondOk("/publish", PublicationJson));

        var publishRequest = new PublishWorkflowPackageRequestDto
        {
            Target = WorkflowPublicationTarget.ProcessEndpoint,
            ProcessId = "geometry.buffer"
        };

        var result = await client.SaveVersionAndPublishAsync(
            SampleRequest(), validate: true, dryRun: false, publish: true, publishRequest);

        Assert.NotNull(result.Publication);
        Assert.Equal("pub-1", result.Publication!.PublicationId);
        Assert.Equal(
            "/api/v1/console/workflow-packages/my-flow/versions/3/publish",
            handler.Requests[^1].Path);
    }

    [Fact]
    public async Task SaveRequest_SerializesGraphAndProcessNode_WithCamelCaseAndStringEnums()
    {
        var (client, handler) = CreateClient(h => h
            .RespondCreated("/workflow-packages", PackageJson)
            .RespondCreated("/versions", VersionJson)
            .RespondOk("/validate", ValidationJson));

        var request = new SaveWorkflowPackageRequestDto
        {
            PackageId = "my-flow",
            Name = "My Flow",
            Graph = new WorkflowGraph
            {
                Nodes =
                [
                    new WorkflowNode { NodeId = "n1", NodeTypeId = "process:geometry.buffer" }
                ],
                Edges =
                [
                    new WorkflowEdge
                    {
                        SourceNodeId = "n1",
                        TargetNodeId = "n2",
                        Kind = WorkflowEdgeKind.Control
                    }
                ]
            }
        };

        await client.SaveVersionAndPublishAsync(
            request, validate: true, dryRun: false, publish: false, publishRequest: null);

        var saveBody = handler.Requests[0].Body!;
        // camelCase property names.
        Assert.Contains("\"packageId\":\"my-flow\"", saveBody, StringComparison.Ordinal);
        Assert.Contains("\"nodeTypeId\":\"process:geometry.buffer\"", saveBody, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\":\"workflow-package.v1\"", saveBody, StringComparison.Ordinal);
        // Enum serialized as the string name, not a number.
        Assert.Contains("\"kind\":\"Control\"", saveBody, StringComparison.Ordinal);
        Assert.DoesNotContain("\"kind\":1", saveBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApiKey_IsSentAsXApiKeyHeader()
    {
        var (client, handler) = CreateClient(
            h => h.RespondCreated("/workflow-packages", PackageJson).RespondCreated("/versions", VersionJson),
            apiKey: "secret-key");

        await client.SaveVersionAndPublishAsync(
            SampleRequest(), validate: false, dryRun: false, publish: false, publishRequest: null);

        Assert.Equal("secret-key", handler.Requests[0].ApiKeyHeader);
        Assert.Null(handler.Requests[0].AuthorizationHeader);
    }

    [Fact]
    public async Task BearerToken_IsSentAsAuthorizationHeader_AndTakesPrecedenceOverApiKey()
    {
        var (client, handler) = CreateClient(
            h => h.RespondCreated("/workflow-packages", PackageJson).RespondCreated("/versions", VersionJson),
            apiKey: "secret-key",
            bearer: "tok-123");

        await client.SaveVersionAndPublishAsync(
            SampleRequest(), validate: false, dryRun: false, publish: false, publishRequest: null);

        Assert.Equal("Bearer tok-123", handler.Requests[0].AuthorizationHeader);
        Assert.Null(handler.Requests[0].ApiKeyHeader);
    }

    [Fact]
    public async Task NonSuccessStatus_RaisesHttpException_WithServerMessage()
    {
        var (client, _) = CreateClient(h => h
            .Respond("/workflow-packages", HttpStatusCode.Unauthorized, "{\"message\":\"Admin authorization required.\"}"));

        var ex = await Assert.ThrowsAsync<GpPublishHttpException>(() =>
            client.SaveVersionAndPublishAsync(
                SampleRequest(), validate: false, dryRun: false, publish: false, publishRequest: null));

        Assert.Contains("401", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Admin authorization required", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedResponseBody_ThrowsHttpExceptionWithoutReadingPastLimit()
    {
        var handler = new OversizedResponseHandler(maxAllowedBytes: 4 * 1024 * 1024 + 65536);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080") };
        var client = new WorkflowPackagePublishClient(http, apiKey: "secret-key");

        var ex = await Assert.ThrowsAsync<GpPublishHttpException>(() =>
            client.SaveVersionAndPublishAsync(
                SampleRequest(), validate: false, dryRun: false, publish: false, publishRequest: null));

        Assert.Contains("size limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StalledResponseBody_TimesOutWithinHttpClientTimeout()
    {
        var handler = new StalledResponseHandler();
        using var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost:8080"),
            Timeout = TimeSpan.FromMilliseconds(150),
        };
        var client = new WorkflowPackagePublishClient(http, apiKey: "secret-key");

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() =>
            client.SaveVersionAndPublishAsync(
                SampleRequest(), validate: false, dryRun: false, publish: false, publishRequest: null));

        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    private sealed class StalledResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StalledStream()),
            });
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class OversizedResponseHandler(long maxAllowedBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new OversizedStream(maxAllowedBytes)),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class OversizedStream(long maxAllowedBytes) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _read += count;
            if (_read > maxAllowedBytes)
            {
                throw new InvalidOperationException($"CLI read exceeded {maxAllowedBytes} bytes.");
            }

            Array.Fill(buffer, (byte)'{', offset, count);
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _read += buffer.Length;
            if (_read > maxAllowedBytes)
            {
                throw new InvalidOperationException($"CLI read exceeded {maxAllowedBytes} bytes.");
            }

            buffer.Span.Fill((byte)'{');
            return ValueTask.FromResult(buffer.Length);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task PublishCli_RedirectResponse_DoesNotFollowOrForwardHeaders()
    {
        using var targetListener = StartLoopbackListener();
        using var originListener = StartLoopbackListener();
        var originTask = ServeRedirectAsync(originListener, ((System.Net.IPEndPoint)targetListener.LocalEndpoint).Port);
        var targetTask = RecordTargetRequestAsync(targetListener);
        var tempDir = Directory.CreateTempSubdirectory("gp-publish-redir-");
        try
        {
            var workflowPath = Path.Join(tempDir.FullName, "workflow.json");
            await File.WriteAllTextAsync(workflowPath, """{"schemaVersion":"workflow-package.v1","nodes":[{"nodeId":"n1","nodeTypeId":"process:geometry.buffer"}]}""");
            var originPort = ((System.Net.IPEndPoint)originListener.LocalEndpoint).Port;
            var exitCode = await GpCli.RunAsync(["publish", "my-flow", "--file", workflowPath, "--server", $"http://127.0.0.1:{originPort}", "--api-key", "test-key-value"]);
            targetListener.Stop();
            originListener.Stop();
            var (targetHit, targetSawApiKey) = await targetTask;
            await originTask;

            Assert.Equal(1, exitCode);
            Assert.False(targetHit, "publish client must not follow redirects");
            Assert.False(targetSawApiKey, "publish client must not forward X-API-Key");
        }
        finally
        {
            targetListener.Stop();
            originListener.Stop();
            tempDir.Delete(recursive: true);
        }
    }

    private static System.Net.Sockets.TcpListener StartLoopbackListener()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static Task ServeRedirectAsync(System.Net.Sockets.TcpListener listener, int targetPort)
        => Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var buf = new byte[4096];
            _ = await stream.ReadAsync(buf);
            var response = System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{targetPort}/api/v1/console/workflow-packages\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response);
            await stream.FlushAsync();
        });

    private static Task<(bool Hit, bool SawApiKey)> RecordTargetRequestAsync(System.Net.Sockets.TcpListener listener)
        => Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var buf = new byte[4096];
                var read = await stream.ReadAsync(buf);
                var reqText = System.Text.Encoding.ASCII.GetString(buf, 0, read);
                var response = System.Text.Encoding.ASCII.GetBytes(
                    "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response);
                await stream.FlushAsync();
                return (true, reqText.Contains("X-API-Key", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException)
            {
                // Listener stopped cleanly because the redirect was not followed.
                return (false, false);
            }
        });

    [Fact]
    public async Task SaveVersionAndPublish_RedirectStatus_ThrowsClearHttpException()
    {
        var handler = new RedirectResponseHandler("http://other.example/redirect");
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080") };
        var client = new WorkflowPackagePublishClient(http, apiKey: "test-key-value");

        var ex = await Assert.ThrowsAsync<GpPublishHttpException>(() =>
            client.SaveVersionAndPublishAsync(SampleRequest(), validate: false, dryRun: false, publish: false, publishRequest: null));

        Assert.Contains("307", ex.Message, StringComparison.Ordinal);
        Assert.Contains("redirect", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RedirectResponseHandler(string location) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri(location);
            response.Content = new StringContent(string.Empty);
            return Task.FromResult(response);
        }
    }
}
