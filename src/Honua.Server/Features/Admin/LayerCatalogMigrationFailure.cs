// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Domain;
using Npgsql;

namespace Honua.Server.Features.Admin;

// Publishing from a connection keeps Honua's layer catalog in that connection's database, so the
// connection's login needs rights to create and write it. A read-only login is told so plainly.
internal static class LayerCatalogMigrationFailure
{
    internal const string ReadOnlyLoginMessage =
        "The connection's login cannot create Honua's layer catalog in its database. Publishing from a " +
        "connection stores the catalog in that database, so the login needs CREATE on the database and " +
        "write access to the honua schema. Use a login with those rights, or import the data instead.";

    internal const string GenericMessage =
        "Preparing Honua's layer catalog in the connection's database failed. Check the server log for the cause.";

    internal static string Describe(DatabaseMigrationResult result)
        => IsPermissionFailure(result.Error) ? ReadOnlyLoginMessage : GenericMessage;

    private static bool IsPermissionFailure(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.ReadOnlySqlTransaction
                })
            {
                return true;
            }
        }

        return false;
    }
}
