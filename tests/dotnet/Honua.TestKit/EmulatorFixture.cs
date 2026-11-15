// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Honua.TestKit;

// Shared emulator fixture for cloud storage tests: Azurite for Azure Blob, and LocalStack for S3
// unless ExternalS3Endpoint names an S3-compatible endpoint that is already running.
public sealed class EmulatorFixture : IAsyncLifetime
{
    // The state object is process-wide and every mutation is serialized by _sharedLock.
    private static readonly SemaphoreSlim _sharedLock = new(1, 1);
    private static readonly EmulatorSharedState SharedState = new();

    private sealed class EmulatorSharedState
    {
        public IContainer? LocalStackContainer { get; set; }
        public IContainer? AzuriteContainer { get; set; }
        public bool SharedInitialized { get; set; }
        public int SharedRefCount { get; set; }
    }

    // Environment variable names expected by tests
    private const string LocalStackServiceUrlEnv = "HONUA_TEST_S3_SERVICE_URL";
    private const string S3BucketEnv = "HONUA_TEST_S3_BUCKET";
    private const string S3RegionEnv = "HONUA_TEST_S3_REGION";
    private const string S3AccessKeyEnv = "HONUA_TEST_S3_ACCESS_KEY";
    private const string S3SecretKeyEnv = "HONUA_TEST_S3_SECRET_KEY";
    private const string S3ForcePathStyleEnv = "HONUA_TEST_S3_FORCE_PATH_STYLE";

    private const string AzureBlobConnectionStringEnv = "HONUA_TEST_AZURE_BLOB_CONNECTION_STRING";
    private const string AzureBlobContainerEnv = "HONUA_TEST_AZURE_BLOB_CONTAINER";

    private sealed record S3Endpoint(string ServiceUrl, string AccessKey, string SecretKey);

    public async Task InitializeAsync()
    {
        await _sharedLock.WaitAsync();
        try
        {
            if (!SharedState.SharedInitialized)
            {
                var externalS3 = ExternalS3Endpoint.FromEnvironment(Environment.GetEnvironmentVariable);
                await StartContainersAsync(externalS3);
                SetEnvironmentVariables(externalS3 is null
                    ? LocalStackEndpoint()
                    : new S3Endpoint(externalS3.ServiceUrl.ToString().TrimEnd('/'), externalS3.AccessKey, externalS3.SecretKey));
                SharedState.SharedInitialized = true;
            }

            SharedState.SharedRefCount++;
        }
        finally
        {
            _sharedLock.Release();
        }
    }

    public async Task DisposeAsync()
    {
        await _sharedLock.WaitAsync();
        try
        {
            if (SharedState.SharedRefCount > 0)
            {
                SharedState.SharedRefCount--;
            }

            if (SharedState.SharedRefCount == 0 && SharedState.SharedInitialized)
            {
                await StopContainersAsync();
                ClearEnvironmentVariables();
                SharedState.SharedInitialized = false;
            }
        }
        finally
        {
            _sharedLock.Release();
        }
    }

    private static S3Endpoint LocalStackEndpoint()
    {
        var container = SharedState.LocalStackContainer
            ?? throw new InvalidOperationException("LocalStack container not started");
        return new S3Endpoint($"http://localhost:{container.GetMappedPublicPort(4566)}", "test", "test");
    }

    private static async Task StartContainersAsync(ExternalS3Endpoint? externalS3)
    {
        if (externalS3 is null)
        {
            SharedState.LocalStackContainer = BuildLocalStackContainer();
        }

        // Start Azurite for Azure Blob emulation
        SharedState.AzuriteContainer = new ContainerBuilder()
            .WithImage("mcr.microsoft.com/azure-storage/azurite:3.31.0")
            .WithPortBinding(10000, true)
            .WithCommand("azurite-blob", "--blobHost", "0.0.0.0", "--blobPort", "10000", "--location", "/data", "--loose", "--skipApiVersionCheck")
            .Build();

        await Task.WhenAll(
            SharedState.LocalStackContainer?.StartAsync() ?? Task.CompletedTask,
            SharedState.AzuriteContainer.StartAsync());

        var azuritePort = SharedState.AzuriteContainer.GetMappedPublicPort(10000);
        await WaitForEmulatorsReadyAsync(S3ReadinessProbe(externalS3), azuritePort);
    }

    private static (string Name, Func<HttpClient, Task<bool>> IsReadyAsync) S3ReadinessProbe(ExternalS3Endpoint? externalS3)
    {
        if (externalS3 is not null)
        {
            return ($"{ExternalS3Endpoint.ServiceUrlEnv} ({externalS3.ServiceUrl})", client => IsExternalS3ReachableAsync(client, externalS3.ServiceUrl));
        }

        var localStackPort = SharedState.LocalStackContainer!.GetMappedPublicPort(4566);
        return ("LocalStack", client => IsLocalStackReadyAsync(client, localStackPort));
    }

    private static IContainer BuildLocalStackContainer()
    {
        return new ContainerBuilder()
            .WithImage("localstack/localstack:3.6.0")
            .WithPortBinding(4566, true)
            .WithEnvironment("SERVICES", "s3")
            .WithEnvironment("DEFAULT_REGION", "us-east-1")
            .WithEnvironment("AWS_DEFAULT_REGION", "us-east-1")
            .WithEnvironment("AWS_ACCESS_KEY_ID", "test")
            .WithEnvironment("AWS_SECRET_ACCESS_KEY", "test")
            .Build();
    }

    private static async Task StopContainersAsync()
    {
        var tasks = new List<Task>();

        if (SharedState.LocalStackContainer is not null)
        {
            tasks.Add(SharedState.LocalStackContainer.DisposeAsync().AsTask());
        }

        if (SharedState.AzuriteContainer is not null)
        {
            tasks.Add(SharedState.AzuriteContainer.DisposeAsync().AsTask());
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }

        SharedState.LocalStackContainer = null;
        SharedState.AzuriteContainer = null;
    }

    private static void SetEnvironmentVariables(S3Endpoint s3)
    {
        if (SharedState.AzuriteContainer is null)
        {
            throw new InvalidOperationException("Azurite container not started");
        }

        Environment.SetEnvironmentVariable(LocalStackServiceUrlEnv, s3.ServiceUrl);
        Environment.SetEnvironmentVariable(S3BucketEnv, "test-bucket");
        Environment.SetEnvironmentVariable(S3RegionEnv, "us-east-1");
        Environment.SetEnvironmentVariable(S3AccessKeyEnv, s3.AccessKey);
        Environment.SetEnvironmentVariable(S3SecretKeyEnv, s3.SecretKey);
        Environment.SetEnvironmentVariable(S3ForcePathStyleEnv, "true");

        // Azurite/Azure Blob environment variables
        var azuritePort = SharedState.AzuriteContainer.GetMappedPublicPort(10000);
        Environment.SetEnvironmentVariable(AzureBlobConnectionStringEnv,
            $"DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:{azuritePort}/devstoreaccount1;");
        Environment.SetEnvironmentVariable(AzureBlobContainerEnv, "test-container");
    }

    private static async Task WaitForEmulatorsReadyAsync(
        (string Name, Func<HttpClient, Task<bool>> IsReadyAsync) s3Probe,
        int azuritePort)
    {
        var timeout = TimeSpan.FromSeconds(120);
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        using var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        Exception? lastError = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            var s3Ready = false;
            var azuriteReady = false;

            try
            {
                s3Ready = await s3Probe.IsReadyAsync(httpClient);
            }
            catch (Exception ex) when (IsTransientHealthCheckFailure(ex))
            {
                lastError = ex;
            }

            try
            {
                azuriteReady = await IsAzuriteReadyAsync(httpClient, azuritePort);
            }
            catch (Exception ex) when (IsTransientHealthCheckFailure(ex))
            {
                lastError = ex;
            }

            if (s3Ready && azuriteReady)
            {
                return;
            }

            await Task.Delay(1000);
        }

        var errorDetails = lastError is null ? string.Empty : $" Last error: {lastError.Message}";
        throw new TimeoutException($"Timed out waiting for {s3Probe.Name} and Azurite to become ready.{errorDetails}");
    }

    private static async Task<bool> IsLocalStackReadyAsync(HttpClient client, int port)
    {
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/_localstack/health");
        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        var body = await response.Content.ReadAsStringAsync();
        return body.Contains("\"s3\": \"available\"", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("\"s3\":\"available\"", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("\"s3\": \"running\"", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("\"s3\":\"running\"", StringComparison.OrdinalIgnoreCase);
    }

    // Any HTTP answer means the endpoint is up; S3 rejects the unsigned request itself.
    private static async Task<bool> IsExternalS3ReachableAsync(HttpClient client, Uri serviceUrl)
    {
        using var response = await client.GetAsync(serviceUrl);
        return true;
    }

    private static async Task<bool> IsAzuriteReadyAsync(HttpClient client, int port)
    {
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/");
        return (int)response.StatusCode < 500;
    }

    private static bool IsTransientHealthCheckFailure(Exception exception)
    {
        return exception is HttpRequestException or TimeoutException or TaskCanceledException;
    }

    private static void ClearEnvironmentVariables()
    {
        Environment.SetEnvironmentVariable(LocalStackServiceUrlEnv, null);
        Environment.SetEnvironmentVariable(S3BucketEnv, null);
        Environment.SetEnvironmentVariable(S3RegionEnv, null);
        Environment.SetEnvironmentVariable(S3AccessKeyEnv, null);
        Environment.SetEnvironmentVariable(S3SecretKeyEnv, null);
        Environment.SetEnvironmentVariable(S3ForcePathStyleEnv, null);
        Environment.SetEnvironmentVariable(AzureBlobConnectionStringEnv, null);
        Environment.SetEnvironmentVariable(AzureBlobContainerEnv, null);
    }
}
