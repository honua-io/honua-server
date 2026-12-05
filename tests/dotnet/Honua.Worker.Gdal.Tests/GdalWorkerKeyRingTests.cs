// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(ProtocolNames.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class GdalWorkerKeyRingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [IntegrationTest]
    public async Task StartAsync_IndependentWorker_VerifiesServingHostSecretsWithoutCreatingKeys()
    {
        var schema = await postgres.CreateIsolatedSchemaAsync(nameof(GdalWorkerKeyRingTests));
        try
        {
            var sql = await File.ReadAllTextAsync(RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "148_CreateControlPlaneState.sql"));
            await postgres.ExecuteDdlUnderLockAsync(sql.Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal));

            using var waiting = BuildHost(schema, HostRole.Worker, new EphemeralWrappingKey());
            await Assert.ThrowsAsync<InvalidOperationException>(() => StartKeyRingAsync(waiting));

            using var producer = BuildHost(schema, HostRole.Serving, new EphemeralWrappingKey());
            var writer = producer.Services.GetRequiredService<IExecutionJobSecretProtector>();
            var secret = writer.Protect("worker credential");
            var seal = writer.Seal("job digest");
            var repository = producer.Services.GetRequiredService<PostgresDataProtectionKeyRepository>();
            var before = repository.GetAllElements().Count;
            Assert.True(before > 0);

            using var worker = BuildHost(schema, HostRole.Worker, new EphemeralWrappingKey());
            await StartKeyRingAsync(worker);
            var verifier = worker.Services.GetRequiredService<IExecutionJobSecretProtector>();
            Assert.Equal("worker credential", verifier.Unprotect(secret));
            Assert.True(verifier.VerifySeal("job digest", seal));
            Assert.False(verifier.VerifySeal("different job digest", seal));

            using var untrusted = BuildHost(schema, HostRole.Worker, new UnavailableWrappingKey());
            await Assert.ThrowsAsync<CryptographicException>(() => StartKeyRingAsync(untrusted));
            Assert.Equal(before, repository.GetAllElements().Count);
        }
        finally
        {
            await postgres.DropSchemaAsync(schema);
        }
    }

    private static Task StartKeyRingAsync(IHost host)
        => ActivatorUtilities.CreateInstance<GdalWorkerKeyRingStartup>(host.Services).StartAsync(CancellationToken.None);

    private enum HostRole { Serving, Worker }

    private IHost BuildHost(string schema, HostRole role, IManagedWrappingKey key)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = postgres.ConnectionString,
            ["Database:Schema"] = schema,
            ["Operations:SecretChannel:KeyRingProvider"] = "AwsKms",
            ["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/11111111-1111-4111-8111-111111111111",
            ["Licensing:Mode"] = "Disabled"
        });
        if (role == HostRole.Worker)
        {
            builder.Services.AddGdalWorker(builder.Configuration);
            builder.Services.AddSingleton(_ => new ManagedKeyRingProtection(key));
        }
        else
        {
            builder.Services.AddSingleton(postgres.DataSource);
            builder.Services.TryAddPostgresExecutionJobStore(builder.Configuration);
            ManagedKeyRingProtection.Register(builder.Services, _ => key);
            ManagedKeyRingProtection.RegisterPostgresRepository(builder.Services);
        }

        return builder.Build();
    }

    private sealed class UnavailableWrappingKey : IManagedWrappingKey
    {
        public Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
            => throw new CryptographicException("Unavailable test wrapping key.");

        public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
            => throw new CryptographicException("Unavailable test wrapping key.");
    }
}
