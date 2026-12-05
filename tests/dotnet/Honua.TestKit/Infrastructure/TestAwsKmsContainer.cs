// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Honua.ControlPlane.Security;

namespace Honua.TestKit;

internal sealed class TestAwsKmsContainer : IAsyncDisposable
{
    private const string Region = "us-east-1";
    private const string Credential = "test";
    private const int Port = 4566;
    private readonly IContainer _container;
    private readonly string _name;

    private TestAwsKmsContainer(string network)
    {
        _name = $"{network}-kms";
        _container = new ContainerBuilder()
            .WithName(_name)
            .WithNetwork(network)
            .WithImage("localstack/localstack:3.6.0")
            .WithEnvironment("SERVICES", "kms")
            .WithEnvironment("AWS_DEFAULT_REGION", Region)
            .WithEnvironment("AWS_ACCESS_KEY_ID", Credential)
            .WithEnvironment("AWS_SECRET_ACCESS_KEY", Credential)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("awslocal", "kms", "list-keys"))
            .Build();
    }

    private string RingKeyArn { get; set; } = string.Empty;
    private string? ConnectionKeyArn { get; set; }

    public IReadOnlyDictionary<string, string> Environment
    {
        get
        {
            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AWS_REGION"] = Region,
                ["AWS_ACCESS_KEY_ID"] = Credential,
                ["AWS_SECRET_ACCESS_KEY"] = Credential,
                ["AWS_ENDPOINT_URL_KMS"] = $"http://{_name}:{Port}",
                ["Operations__SecretChannel__KeyRingProvider"] = "AwsKms",
                ["Operations__SecretChannel__AwsKmsKeyArn"] = RingKeyArn,
            };
            if (ConnectionKeyArn is not null)
            {
                environment.Add("Operations__SecretChannel__AwsKmsConnectionKeyArn", ConnectionKeyArn);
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

    private static async Task<TestAwsKmsContainer> StartAsync(string network, FixtureKeys keys)
    {
        TestAwsKmsContainer? pending = null;
        try
        {
            pending = new TestAwsKmsContainer(network);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await pending._container.StartAsync(timeout.Token);
            pending.RingKeyArn = await pending.CreateKeyAsync(timeout.Token);
            if (keys == FixtureKeys.Server)
            {
                pending.ConnectionKeyArn = await pending.CreateKeyAsync(timeout.Token);
            }

            var started = pending;
            pending = null;
            return started;
        }
        finally
        {
            if (pending is not null)
            {
                await pending.DisposeAsync();
            }
        }
    }

    public IManagedWrappingKey CreateRingWriter() => new RingWriter(this);

    private async Task<string> CreateKeyAsync(CancellationToken cancellationToken)
    {
        var arn = await ExecuteAsync(["awslocal", "kms", "create-key", "--query", "KeyMetadata.Arn", "--output", "text"], cancellationToken);
        return arn.StartsWith("arn:aws:kms:", StringComparison.Ordinal)
            ? arn
            : throw new InvalidOperationException("The local KMS failed to create a symmetric key ARN.");
    }

    private async Task<string> ExecuteAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var result = await _container.ExecAsync(arguments, cancellationToken);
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
            var ciphertext = await kms.ExecuteAsync(
                [
                    "sh", "-c", """
                    trap 'rm -f "$1"' EXIT
                    awslocal kms encrypt --key-id "$2" --plaintext "fileb://$1" \
                        --encryption-context "HonuaPurpose=$3" --query CiphertextBlob --output text
                    """, "encrypt", input, kms.RingKeyArn, context.Purpose,
                ], cancellationToken);
            return Convert.FromBase64String(ciphertext);
        }

        public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
