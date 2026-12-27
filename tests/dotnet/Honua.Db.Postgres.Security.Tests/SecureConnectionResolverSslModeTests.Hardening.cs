// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Db.Postgres.Security.Tests;

public sealed partial class SecureConnectionResolverSslModeTests
{
    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData("Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require")]
    [InlineData("Host=   ;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require")]
    [InlineData("Host=,;Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require")]
    public async Task ResolveConnectionStringAsync_PostgresSecretOmittingHostWithDeclaredHost_FailsClosed(
        string resolvedConnectionString)
    {
        var connection = CreateSecretReferenceConnection(host: "db.example.com", port: 5432);
        var resolver = CreateResolver(connection, resolvedConnectionString);

        var failure = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync(connection.Name));

        Assert.Equal(ConnectionFailureReason.SecurityPolicy, failure.Reason);
        Assert.NotNull(failure.InnerException);
        Assert.Contains("resolved host does not match configured host", failure.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Fact]
    public async Task ResolveConnectionStringAsync_PostgresSecretOmittingHostWithoutDeclaredHost_FailsClosed()
    {
        var connection = CreateSecretReferenceConnection(host: DataConnection.SecretReferenceMetadataPlaceholder, port: 0);
        var resolver = CreateResolver(
            connection,
            "Port=5432;Database=analytics;Username=app;Password=secret;SslMode=Require");

        var failure = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync(connection.Name));

        Assert.Equal(ConnectionFailureReason.SecurityPolicy, failure.Reason);
        Assert.NotNull(failure.InnerException);
        Assert.Contains("names no network host", failure.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData(SslMode.VerifyCa, "Require")]
    [InlineData(SslMode.VerifyFull, "Require")]
    [InlineData(SslMode.VerifyFull, "VerifyCA")]
    public async Task ResolveConnectionStringAsync_EncryptedPostgresWithWeakerSslMode_RefusesDowngrade(
        SslMode configuredMode,
        string storedSslMode)
    {
        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: "production-analytics",
            host: "db.example.com",
            port: 5432,
            databaseName: "analytics",
            username: "app",
            encryptedConnectionString: [1, 2, 3],
            encryptionKeyVersion: 1,
            createdBy: "test",
            sslRequired: true,
            sslMode: configuredMode);

        var resolver = CreateResolver(
            connection,
            $"Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode={storedSslMode}");

        var failure = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync(connection.Name));

        Assert.Equal(ConnectionFailureReason.SecurityPolicy, failure.Reason);
        Assert.NotNull(failure.InnerException);
        Assert.Contains("requires SSL mode", failure.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData(SslMode.VerifyCa, "Require")]
    [InlineData(SslMode.VerifyFull, "Require")]
    [InlineData(SslMode.VerifyFull, "VerifyCA")]
    public async Task ValidateConnectionStringAsync_DirectValidationWithWeakerSslMode_RefusesDowngrade(
        SslMode configuredMode,
        string candidateSslMode)
    {
        var connection = CreateSecretReferenceConnection(host: "db.example.com", port: 5432);
        connection.SslMode = configuredMode;
        var candidate = $"Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode={candidateSslMode}";
        var resolver = CreateResolver(connection, candidate);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resolver.ValidateConnectionStringAsync(connection, candidate));

        Assert.Contains("requires SSL mode", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Trait("Tier", "Fast")]
    [SecurityTest]
    [Theory]
    [InlineData(SslMode.VerifyCa, "VerifyCA")]
    [InlineData(SslMode.VerifyCa, "VerifyFull")]
    [InlineData(SslMode.VerifyFull, "VerifyFull")]
    public async Task ValidateConnectionStringAsync_EqualOrStricterPostgresSslMode_Succeeds(
        SslMode configuredMode,
        string candidateSslMode)
    {
        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: "production-analytics",
            host: "db.example.com",
            port: 5432,
            databaseName: "analytics",
            username: "app",
            encryptedConnectionString: [1, 2, 3],
            encryptionKeyVersion: 1,
            createdBy: "test",
            sslRequired: true,
            sslMode: configuredMode);

        var candidate = $"Host=db.example.com;Port=5432;Database=analytics;Username=app;Password=secret;SslMode={candidateSslMode}";
        var resolver = CreateResolver(connection, candidate);

        var resolved = await resolver.ResolveConnectionStringAsync(connection.Name);

        Assert.Equal(candidate, resolved);
    }
}
