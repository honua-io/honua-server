// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

[CollectionDefinition(nameof(GdalTaskRoleCredentialTests), DisableParallelization = true)]
public sealed class GdalTaskRoleCredentialGroup;

// The worker process sees only what an ECS task role provides: a credentials endpoint and no static keys.
[Collection(nameof(GdalTaskRoleCredentialTests))]
public sealed class GdalTaskRoleCredentialTests : IAsyncLifetime, IDisposable
{
    private const string RegisteredObject = "/vsis3/registered-bucket/input.tif";
    private const string PrintAwsEnvironment = "env | grep ^AWS_ || true";

    private static readonly string[] CredentialVariables =
    [
        "AWS_ACCESS_KEY_ID",
        "AWS_SECRET_ACCESS_KEY",
        "AWS_SESSION_TOKEN",
        "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI",
        "AWS_CONTAINER_CREDENTIALS_FULL_URI",
    ];

    private readonly Dictionary<string, string?> _originalEnvironment =
        CredentialVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    private readonly HttpListener _credentialsEndpoint = new();
    private Task _serving = Task.CompletedTask;
    private HttpStatusCode _endpointStatus = HttpStatusCode.OK;
    private int _credentialRequests;

    public Task InitializeAsync()
    {
        var address = $"http://127.0.0.1:{FreePort()}/role/";
        _credentialsEndpoint.Prefixes.Add(address);
        _credentialsEndpoint.Start();
        _serving = ServeCredentialsAsync();
        foreach (var name in CredentialVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        Environment.SetEnvironmentVariable("AWS_CONTAINER_CREDENTIALS_FULL_URI", address);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var (name, value) in _originalEnvironment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        _credentialsEndpoint.Close();
        await _serving;
    }

    public void Dispose() => ((IDisposable)_credentialsEndpoint).Dispose();

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_RegisteredS3Object_ReceivesOnlyTheSessionCredentials()
    {
        using var trusted = GdalRemoteInputScope.Trust(RegisteredObject);

        var environment = await PrintChildEnvironmentAsync(new AwsS3Options(), RegisteredObject);

        environment.Should().Contain("AWS_ACCESS_KEY_ID=role-access")
            .And.Contain("AWS_SECRET_ACCESS_KEY=role-secret")
            .And.Contain("AWS_SESSION_TOKEN=role-session")
            .And.NotContain("AWS_CONTAINER_", "the child must not be able to mint further role credentials");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_ObjectPathNotDeclaredByTheExecutor_ReceivesNoCredentials()
    {
        var environment = await PrintChildEnvironmentAsync(new AwsS3Options(), RegisteredObject);

        environment.Should().NotContain("role-").And.NotContain("AWS_CONTAINER_");
        _credentialRequests.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_ConfiguredStorageKeys_TakePrecedenceOverTheTaskRole()
    {
        using var trusted = GdalRemoteInputScope.Trust(RegisteredObject);
        var configured = new AwsS3Options { AccessKeyId = "configured-access", SecretAccessKey = "configured-secret" };

        var environment = await PrintChildEnvironmentAsync(configured, RegisteredObject);

        environment.Should().Contain("AWS_ACCESS_KEY_ID=configured-access").And.NotContain("role-");
        _credentialRequests.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_CredentialsEndpointFails_DoesNotStartTheTool()
    {
        _endpointStatus = HttpStatusCode.Forbidden;
        using var trusted = GdalRemoteInputScope.Trust(RegisteredObject);

        var run = () => PrintChildEnvironmentAsync(new AwsS3Options(), RegisteredObject);

        (await run.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*task role*").Which.Message.Should().NotContain("127.0.0.1");
    }

    private static async Task<string> PrintChildEnvironmentAsync(AwsS3Options s3Options, string argument)
    {
        var runner = new ProcessGdalCommandRunner(
            Options.Create(new GdalHardeningOptions()),
            Options.Create(s3Options),
            Options.Create(new AzureBlobOptions()),
            NullLogger<ProcessGdalCommandRunner>.Instance);

        var result = await runner.RunAsync(
            "/bin/sh", ["-c", PrintAwsEnvironment, argument], Path.GetTempPath(), CancellationToken.None);

        result.Succeeded.Should().BeTrue(result.StandardError);
        return result.StandardOutput;
    }

    private async Task ServeCredentialsAsync()
    {
        while (_credentialsEndpoint.IsListening)
        {
            HttpListenerContext request;
            try
            {
                request = await _credentialsEndpoint.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            Interlocked.Increment(ref _credentialRequests);
            var body = Encoding.UTF8.GetBytes($$"""
                {"AccessKeyId":"role-access","SecretAccessKey":"role-secret","Token":"role-session","Expiration":"{{DateTime.UtcNow.AddHours(6):yyyy-MM-ddTHH:mm:ssZ}}"}
                """);
            request.Response.StatusCode = (int)_endpointStatus;
            request.Response.ContentType = "application/json";
            await request.Response.OutputStream.WriteAsync(body);
            request.Response.Close();
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
