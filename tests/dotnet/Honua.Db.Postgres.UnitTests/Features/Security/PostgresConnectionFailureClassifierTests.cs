// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using System.Security.Authentication;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Security;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Security;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresConnectionFailureClassifierTests
{
    [Theory]
    [InlineData(SocketError.HostNotFound, ConnectionFailureReason.HostNotFound)]
    [InlineData(SocketError.ConnectionRefused, ConnectionFailureReason.ConnectionRefused)]
    [InlineData(SocketError.TimedOut, ConnectionFailureReason.Timeout)]
    public void Classify_SocketFailureWrappedByNpgsql_NamesTheNetworkReason(SocketError error, ConnectionFailureReason expected)
    {
        var exception = new NpgsqlException("Failed to connect", new SocketException((int)error));

        PostgresConnectionFailureClassifier.Classify(exception).Should().Be(expected);
    }

    [Fact]
    public void Classify_ConnectTimeout_IsTimeout()
    {
        var exception = new NpgsqlException("Exception while connecting", new TimeoutException());

        PostgresConnectionFailureClassifier.Classify(exception).Should().Be(ConnectionFailureReason.Timeout);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.InvalidPassword, "password authentication failed", ConnectionFailureReason.AuthenticationFailed)]
    [InlineData(PostgresErrorCodes.InvalidAuthorizationSpecification, "no pg_hba.conf entry for host, SSL off", ConnectionFailureReason.TlsRequired)]
    [InlineData(PostgresErrorCodes.InvalidAuthorizationSpecification, "no pg_hba.conf entry for host, no encryption", ConnectionFailureReason.TlsRequired)]
    [InlineData(PostgresErrorCodes.InvalidAuthorizationSpecification, "role does not exist", ConnectionFailureReason.AuthenticationFailed)]
    [InlineData(PostgresErrorCodes.InvalidCatalogName, "database does not exist", ConnectionFailureReason.DatabaseNotFound)]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, "permission denied for database", ConnectionFailureReason.InsufficientPrivilege)]
    [InlineData(PostgresErrorCodes.DiskFull, "disk full", ConnectionFailureReason.Unknown)]
    public void Classify_ServerError_MapsSqlState(string sqlState, string messageText, ConnectionFailureReason expected)
    {
        var exception = new PostgresException(messageText, "FATAL", "FATAL", sqlState);

        PostgresConnectionFailureClassifier.Classify(exception).Should().Be(expected);
    }

    [Fact]
    public void Classify_TlsHandshakeFailure_IsTlsFailed()
    {
        var exception = new NpgsqlException("Exception while connecting", new AuthenticationException("remote certificate is invalid"));

        PostgresConnectionFailureClassifier.Classify(exception).Should().Be(ConnectionFailureReason.TlsFailed);
    }

    [Fact]
    public void Classify_UnrecognisedFailure_IsUnknown()
    {
        PostgresConnectionFailureClassifier.Classify(new InvalidOperationException("boom")).Should().Be(ConnectionFailureReason.Unknown);
    }
}
