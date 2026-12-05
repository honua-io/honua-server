// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Security.Domain;

/// <summary>Why a data connection cannot be used, in terms an operator can act on.</summary>
public enum ConnectionFailureReason
{
    Unknown,
    HostNotFound,
    ConnectionRefused,
    Timeout,
    AuthenticationFailed,
    TlsRequired,
    TlsFailed,
    DatabaseNotFound,
    PostGisMissing,
    InsufficientPrivilege,
    Inactive,
    CredentialsUnreadable,
    SecurityPolicy,
}

/// <summary>The result of testing a data connection, with the failure reason when it is unhealthy.</summary>
public sealed record ConnectionTestOutcome
{
    public static ConnectionTestOutcome Healthy { get; } = new() { IsHealthy = true };

    public bool IsHealthy { get; private init; }

    public ConnectionFailureReason? FailureReason { get; private init; }

    public static ConnectionTestOutcome Failed(ConnectionFailureReason reason) => new() { FailureReason = reason };
}

/// <summary>Stable codes and client-safe messages for each connection failure reason.</summary>
/// <remarks>Messages name no host, address, user or secret, so they can be returned to any admin caller.</remarks>
public static class ConnectionFailureDescriptions
{
    public const string HealthyMessage = "Connection is healthy";

    public static string Code(ConnectionFailureReason reason) => reason switch
    {
        ConnectionFailureReason.HostNotFound => "host-not-found",
        ConnectionFailureReason.ConnectionRefused => "connection-refused",
        ConnectionFailureReason.Timeout => "timeout",
        ConnectionFailureReason.AuthenticationFailed => "authentication-failed",
        ConnectionFailureReason.TlsRequired => "tls-required",
        ConnectionFailureReason.TlsFailed => "tls-failed",
        ConnectionFailureReason.DatabaseNotFound => "database-not-found",
        ConnectionFailureReason.PostGisMissing => "postgis-missing",
        ConnectionFailureReason.InsufficientPrivilege => "insufficient-privilege",
        ConnectionFailureReason.Inactive => "inactive",
        ConnectionFailureReason.CredentialsUnreadable => "credentials-unreadable",
        ConnectionFailureReason.SecurityPolicy => "security-policy",
        _ => "unknown",
    };

    public static string Message(ConnectionFailureReason reason) => reason switch
    {
        ConnectionFailureReason.HostNotFound =>
            "The database host name could not be resolved. Check the host name for typos and that the server can resolve it.",
        ConnectionFailureReason.ConnectionRefused =>
            "The database host refused the connection. Check the port and that the database is running and accepts network connections.",
        ConnectionFailureReason.Timeout =>
            "The database did not answer in time. Check that it is reachable from the server: on AWS, the database's security group must allow inbound traffic on its port from the server task's security group, and both must be in routable subnets.",
        ConnectionFailureReason.AuthenticationFailed =>
            "The database refused the user name or password.",
        ConnectionFailureReason.TlsRequired =>
            "The database requires an encrypted connection. Set the SSL mode to Require or stricter.",
        ConnectionFailureReason.TlsFailed =>
            "The encrypted connection could not be established. Check that the database offers TLS and that its certificate matches the chosen SSL mode.",
        ConnectionFailureReason.DatabaseNotFound =>
            "The database name does not exist on this server.",
        ConnectionFailureReason.PostGisMissing =>
            "PostGIS is not installed in this database. Run CREATE EXTENSION postgis; in it, or choose a database that has PostGIS.",
        ConnectionFailureReason.InsufficientPrivilege =>
            "The database user lacks the privileges this needs.",
        ConnectionFailureReason.Inactive =>
            "The connection is inactive. Reactivate it before testing or using it.",
        ConnectionFailureReason.CredentialsUnreadable =>
            "The connection's stored credentials or secret reference could not be read. Check that the secret exists and that the server may read it.",
        ConnectionFailureReason.SecurityPolicy =>
            "The resolved connection string does not satisfy the connection security policy.",
        _ =>
            "Connection test failed. The server log has the details.",
    };
}
