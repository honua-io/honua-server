// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.OperateFixtures;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using static Honua.Server.Tests.Features.Admin.HttpRbacSecuritySweepFakes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class HttpRbacSecuritySweepTests
{
    [UnitTest]
    public async Task HttpServingCustomerProbe_OversizedBody_StopsReadingAndReturnsTrueWithoutMutatingTimeout()
    {
        var handler = new OversizedStreamingHandler(new ReadLimitStream(maxBytes: 128 * 1024));
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var probe = new HttpServingCustomerProbe(
            factory,
            Options.Create(new RestoreCellOptions { CustomerProbeUrl = "https://probe.example/health" }));

        var succeeded = await probe.SucceededAsync(CancellationToken.None);

        succeeded.Should().BeTrue();
        client.Timeout.Should().Be(TimeSpan.FromSeconds(7));
    }

    [UnitTest]
    public async Task HttpServingCustomerProbe_OversizedWhitespaceBody_ReturnsFalseWithoutBufferingAll()
    {
        var stream = new RepeatingWhitespaceStream(totalBytes: 256 * 1024, maxAllowedRead: 128 * 1024);
        var handler = new OversizedStreamingHandler(stream);
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var probe = new HttpServingCustomerProbe(
            factory,
            Options.Create(new RestoreCellOptions { CustomerProbeUrl = "https://probe.example/whitespace" }));

        var succeeded = await probe.SucceededAsync(CancellationToken.None);

        succeeded.Should().BeFalse();
        stream.BytesRead.Should().BeLessThanOrEqualTo(64 * 1024);
    }

    [UnitTest]
    public async Task AzureBatchDataPlaneClient_OversizedErrorBody_StopsReadingPastLimit()
    {
        var stream = new ReadLimitStream(maxBytes: 128 * 1024, fillByte: (byte)'e');
        var handler = new OversizedStreamingHandler(stream, HttpStatusCode.InternalServerError);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        var client = new AzureBatchDataPlaneClient(
            factory,
            NullLogger<AzureBatchDataPlaneClient>.Instance,
            new StaticTokenCredential());

        var act = () => client.TerminateJobAsync("https://acct.eastus.batch.azure.com", "job-1");

        await act.Should().ThrowAsync<HttpRequestException>()
            .Where(ex => ex.StatusCode == HttpStatusCode.InternalServerError);
        stream.BytesRead.Should().BeLessThanOrEqualTo(64 * 1024);
    }

    [UnitTest]
    public async Task AzureBatchDataPlaneClient_OversizedSuccessJson_StopsReadingPastLimit()
    {
        var stream = new RepeatingJsonStream(totalBytes: 2 * 1024 * 1024, maxAllowedRead: 1024 * 1024 + 4096);
        var handler = new OversizedStreamingHandler(stream, HttpStatusCode.OK);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        var client = new AzureBatchDataPlaneClient(
            factory,
            NullLogger<AzureBatchDataPlaneClient>.Instance,
            new StaticTokenCredential());

        var act = () => client.GetJobStateAsync("https://acct.eastus.batch.azure.com", "job-1");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*byte limit*");
        stream.BytesRead.Should().BeLessThanOrEqualTo(1024 * 1024 + 8192);
    }

    [UnitTest]
    public async Task ComposeProjectController_Status_CapsOversizedProbeBodyWithoutWaitingForEof()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var root = Directory.CreateTempSubdirectory("honua-compose-cap-");
        try
        {
            var serverTask = ServePartialOversizedBodyAsync(listener, timeout.Token);
            using var controller = new ComposeProjectController(
                CreateComposeOptions(root.FullName, port),
                CreateRunningComposeDockerMock());

            var response = await controller.ExecuteAsync(
                new ComposeExecutorRequest { Op = "status", RequestId = "req-1" },
                timeout.Token);

            response.Ok.Should().BeTrue(response.Message ?? response.Code);
            response.CustomerBody.Should().NotBeNullOrEmpty();
            Encoding.UTF8.GetByteCount(response.CustomerBody!).Should().BeLessThanOrEqualTo(4096);
            await StopServerAsync(timeout, serverTask);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [UnitTest]
    public async Task ObservabilityEndpoints_GetTelemetryStatus_RedactsOtlpEndpointSecrets()
    {
        await using var app = await BuildObservabilityAppAsync(
            "https://user:s3cr3t@collector.example.com/v1/traces?api_key=topsecret#frag");
        using var client = app.GetTestClient();

        var response = await client.GetAsync("/api/v1/admin/observability/telemetry");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("otlpEndpoint").GetString()
            .Should().Be("https://collector.example.com/v1/traces");
        body.Should().NotContain("s3cr3t").And.NotContain("topsecret").And.NotContain("frag");
    }

    [UnitTest]
    public async Task OperateObservabilityFixtureEndpoints_TenantBoundAdmin_Returns403()
    {
        await using var app = await BuildFixtureAppAsync();
        using var client = app.GetTestClient();

        var response = await client.PostAsync(
            "/api/v1/admin/dev/fixtures/operate-observability/console-testcontainers-v1",
            content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static async Task StopServerAsync(CancellationTokenSource timeout, Task serverTask)
    {
        await timeout.CancelAsync();
        try
        {
            await serverTask;
        }
        catch (OperationCanceledException)
        {
            // Expected after client stops reading past the cap.
        }
    }

    private static async Task<WebApplication> BuildObservabilityAppAsync(string otlpEndpoint)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tracing:Enabled"] = "true",
            ["Tracing:OtlpEndpoint"] = otlpEndpoint,
        });
        builder.Services.AddApiVersioning();
        builder.Services.AddAuthentication(AuthScheme)
            .AddScheme<AuthenticationSchemeOptions, PlatformAdminAuthHandler>(AuthScheme, _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireAuthenticatedUser());
            options.AddPolicy(AuthenticationExtensions.OpsReadPolicy, policy => policy.RequireAuthenticatedUser());
        });
        builder.Services.Configure<TracingOptions>(options =>
        {
            options.Enabled = true;
            options.OtlpEndpoint = otlpEndpoint;
        });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAdminObservabilityEndpoints();
        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> BuildFixtureAppAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddApiVersioning();
        builder.Services.AddAuthentication(AuthScheme)
            .AddScheme<AuthenticationSchemeOptions, TenantBoundAdminAuthHandler>(AuthScheme, _ => { });
        builder.Services.AddAuthorization(options =>
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy => policy.RequireAuthenticatedUser()));
        builder.Services.Configure<TenantContextOptions>(options => options.Enabled = true);
        builder.Services.Configure<OperateObservabilityFixtureOptions>(options =>
        {
            options.Enabled = true;
            options.Profile = "console-testcontainers-v1";
            options.SeedOnStartup = false;
        });
        builder.Services.AddSingleton(sp => new OperateObservabilityFixtureSeeder(
            sp,
            TimeProvider.System,
            NullLogger<OperateObservabilityFixtureSeeder>.Instance));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOperateObservabilityFixtureEndpoints();
        await app.StartAsync();
        return app;
    }

    private static ComposeExecutorOptions CreateComposeOptions(string root, int port)
    {
        var composeFile = Path.Join(root, "docker-compose.yml");
        File.WriteAllText(composeFile, "services: {}\n");
        var backupDir = Path.Join(root, "backups");
        Directory.CreateDirectory(backupDir);
        return new ComposeExecutorOptions
        {
            ProjectDirectory = root,
            ProjectName = "sweep-test",
            ComposeFile = "docker-compose.yml",
            ServiceName = "honua",
            BackupDirectory = backupDir,
            PostgresService = "postgres",
            DatabaseName = "honua",
            DatabaseUser = "honua",
            HealthProbeUrl = $"http://127.0.0.1:{port}/health",
            CustomerProbeUrl = $"http://127.0.0.1:{port}/customer",
            ReleaseImage = "ghcr.io/honua/server@sha256:" + new string('a', 64),
            ProbeTimeoutSeconds = 2,
        };
    }

    private static IDockerComposeProcess CreateRunningComposeDockerMock()
    {
        var docker = Substitute.For<IDockerComposeProcess>();
        docker.RunAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var args = call.ArgAt<IReadOnlyList<string>>(0);
                var output = args.Contains("ps")
                    ? "{\"ID\":\"serving\",\"Service\":\"honua\",\"Project\":\"sweep-test\",\"State\":\"running\"}\n"
                    : args.Contains("{{.Image}}") || args.Contains("{{.Id}}") ? "sha256:abc"
                    : args.Any(a => a.Contains("to_regclass", StringComparison.Ordinal))
                        ? "public.schema_version_reader_compatibility\n"
                    : args.Any(a => a.Contains("FROM public.schema_versions", StringComparison.Ordinal))
                        ? "001_Init.sql\n"
                    : string.Empty;
                return Task.FromResult(new DockerProcessResult(0, output, string.Empty));
            });
        return docker;
    }

    private static async Task ServePartialOversizedBodyAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 2; i++)
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(cancellationToken);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken)))
            {
                // Drain HTTP request headers.
            }

            if (requestLine?.StartsWith("GET /health", StringComparison.Ordinal) == true)
            {
                var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                await stream.WriteAsync(ok, cancellationToken);
                continue;
            }

            var header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 65536\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n");
            var partial = Encoding.ASCII.GetBytes(new string('x', 8192));
            await stream.WriteAsync(header, cancellationToken);
            await stream.WriteAsync(partial, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
