// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using System.Security.Authentication;
using Honua.Core.Features.Security.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security;

internal static class PostgresConnectionFailureClassifier
{
    public static ConnectionFailureReason Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (ClassifyOne(current) is { } reason)
            {
                return reason;
            }
        }

        return ConnectionFailureReason.Unknown;
    }

    private static ConnectionFailureReason? ClassifyOne(Exception exception) => exception switch
    {
        PostgresException postgres => ClassifyServerError(postgres),
        SocketException socket => ClassifySocketError(socket.SocketErrorCode),
        TimeoutException => ConnectionFailureReason.Timeout,
        AuthenticationException => ConnectionFailureReason.TlsFailed,
        NpgsqlException npgsql when IsServerWithoutTls(npgsql) => ConnectionFailureReason.TlsFailed,
        _ => null,
    };

    private static ConnectionFailureReason ClassifyServerError(PostgresException exception) => exception.SqlState switch
    {
        PostgresErrorCodes.InvalidPassword => ConnectionFailureReason.AuthenticationFailed,
        PostgresErrorCodes.InvalidAuthorizationSpecification when IsPlaintextRefusal(exception) => ConnectionFailureReason.TlsRequired,
        PostgresErrorCodes.InvalidAuthorizationSpecification => ConnectionFailureReason.AuthenticationFailed,
        PostgresErrorCodes.InvalidCatalogName => ConnectionFailureReason.DatabaseNotFound,
        PostgresErrorCodes.InsufficientPrivilege => ConnectionFailureReason.InsufficientPrivilege,
        _ => ConnectionFailureReason.Unknown,
    };

    private static ConnectionFailureReason? ClassifySocketError(SocketError error) => error switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => ConnectionFailureReason.HostNotFound,
        SocketError.ConnectionRefused => ConnectionFailureReason.ConnectionRefused,
        SocketError.TimedOut => ConnectionFailureReason.Timeout,
        _ => null,
    };

    // pg_hba.conf refuses an unencrypted session with "... SSL off" (PostgreSQL 15 and earlier) or "... no encryption".
    private static bool IsPlaintextRefusal(PostgresException exception)
        => exception.MessageText.Contains("SSL off", StringComparison.OrdinalIgnoreCase)
            || exception.MessageText.Contains("no encryption", StringComparison.OrdinalIgnoreCase);

    private static bool IsServerWithoutTls(NpgsqlException exception)
        => exception.Message.Contains("SSL connection requested", StringComparison.OrdinalIgnoreCase);
}
