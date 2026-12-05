// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.TestKit;

internal sealed class TestAwsKmsContainer : IAsyncDisposable
{
    private const string Region = "us-east-1";
    private const string Credential = "test";
    private const int Port = 4566;
    private readonly IContainer _container;
    private readonly KeyArns _keys;

    private TestAwsKmsContainer(IContainer container, string endpoint, KeyArns keys)
    {
        _container = container;
        Endpoint = endpoint;
        _keys = keys;
    }

    private string Endpoint { get; }

    private sealed record KeyArns(string Ring, string? Connections);

    public IReadOnlyDictionary<string, string> Environment
    {
        get
        {
            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AWS_REGION"] = Region,
                ["AWS_ACCESS_KEY_ID"] = Credential,
                ["AWS_SECRET_ACCESS_KEY"] = Credential,
                ["AWS_ENDPOINT_URL_KMS"] = Endpoint,
                ["Operations__SecretChannel__KeyRingProvider"] = "AwsKms",
                ["Operations__SecretChannel__AwsKmsKeyArn"] = _keys.Ring,
            };
            if (_keys.Connections is { } connectionKeyArn)
            {
                environment.Add("Operations__SecretChannel__AwsKmsConnectionKeyArn", connectionKeyArn);
            }

            return environment;
        }
    }

    private enum FixtureKeys
    {
        KeyRing,
        Server
    }

    public static Task<TestAwsKmsContainer> StartAsync(string network) => StartAsync(network, FixtureKeys.Server);

    public static Task<TestAwsKmsContainer> StartKeyRingAsync(string network) => StartAsync(network, FixtureKeys.KeyRing);

    public static Task<TestAwsKmsContainer> StartForHostAsync() => StartAsync(null, FixtureKeys.Server);

    private static async Task<TestAwsKmsContainer> StartAsync(string? network, FixtureKeys keys)
    {
        var builder = new ContainerBuilder()
            .WithImage("localstack/localstack:3.6.0")
            .WithEnvironment("SERVICES", "kms")
            .WithEnvironment("AWS_DEFAULT_REGION", Region)
            .WithEnvironment("AWS_ACCESS_KEY_ID", Credential)
            .WithEnvironment("AWS_SECRET_ACCESS_KEY", Credential)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("awslocal", "kms", "list-keys"));
        var container = (network is null
            ? builder.WithPortBinding(Port, true)
            : builder.WithName($"{network}-kms").WithNetwork(network)).Build();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await container.StartAsync(timeout.Token);
            var ringKeyArn = await CreateKeyAsync(container, timeout.Token);
            var connectionKeyArn = keys == FixtureKeys.Server ? await CreateKeyAsync(container, timeout.Token) : null;
            var endpoint = network is null
                ? $"http://{container.Hostname}:{container.GetMappedPublicPort(Port)}"
                : $"http://{container.Name.TrimStart('/')}:{Port}";
            return new TestAwsKmsContainer(container, endpoint, new KeyArns(ringKeyArn, connectionKeyArn));
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    public async Task SeedServingKeyRingAsync(PostgresFixture postgres)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(postgres.DataSource);
        services.AddSingleton(new JobStoreDatabase(postgres.DataSource));
        ManagedKeyRingProtection.Register(services, _ => new RingWriter(this));
        ManagedKeyRingProtection.RegisterPostgresRepository(services);
        await using var serving = services.BuildServiceProvider();
        var now = DateTimeOffset.UtcNow;
        serving.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
    }

    private static async Task<string> CreateKeyAsync(IContainer container, CancellationToken cancellationToken)
    {
        var arn = await ExecuteAsync(container, ["awslocal", "kms", "create-key", "--query", "KeyMetadata.Arn", "--output", "text"], cancellationToken);
        return arn.StartsWith("arn:aws:kms:", StringComparison.Ordinal)
            ? arn
            : throw new InvalidOperationException("The local KMS failed to create a symmetric key ARN.");
    }

    private static async Task<string> ExecuteAsync(IContainer container, string[] arguments, CancellationToken cancellationToken)
    {
        var result = await container.ExecAsync(arguments, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Local KMS command failed with exit code {result.ExitCode}.");
        }

        return result.Stdout.Trim();
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    // The production worker is read-only. The test seeds an initial key as its serving-host counterpart.
    private sealed class RingWriter(TestAwsKmsContainer kms) : IManagedWrappingKey
    {
        public async Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
        {
            var input = $"/tmp/honua-kms-plaintext-{Guid.NewGuid():N}";
            await kms._container.CopyAsync(plaintext, input,
                fileMode: UnixFileModes.UserRead | UnixFileModes.UserWrite, ct: cancellationToken);
            var ciphertext = await ExecuteAsync(kms._container,
                [
                    "sh", "-c", """
                    trap 'rm -f "$1"' EXIT
                    awslocal kms encrypt --key-id "$2" --plaintext "fileb://$1" \
                        --encryption-context "HonuaPurpose=$3" --query CiphertextBlob --output text
                    """, "encrypt", input, kms._keys.Ring, context.Purpose,
                ], cancellationToken);
            return Convert.FromBase64String(ciphertext);
        }

        public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
