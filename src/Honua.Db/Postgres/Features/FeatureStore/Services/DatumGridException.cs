// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal static class DatumGridException
{
    internal const string MissingGridMessage =
        "The datum catalog grid is not installed. The request failed instead of falling back to a null transform.";

    internal static bool IsMissingGrid(PostgresException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!string.Equals(exception.SqlState, PostgresErrorCodes.InternalError, StringComparison.Ordinal))
        {
            return false;
        }

        var message = string.IsNullOrEmpty(exception.MessageText) ? exception.Message : exception.MessageText;
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        if (message.Contains("hgridshift", StringComparison.OrdinalIgnoreCase)
            || message.Contains("vgridshift", StringComparison.OrdinalIgnoreCase)
            || message.Contains("datum shift", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return message.Contains("grid", StringComparison.OrdinalIgnoreCase)
            && HasTransformGridContext(message);
    }

    private static bool HasTransformGridContext(string message)
        => message.Contains("proj", StringComparison.OrdinalIgnoreCase)
            || message.Contains("transform", StringComparison.OrdinalIgnoreCase)
            || message.Contains("datum", StringComparison.OrdinalIgnoreCase);

    internal static ValidationException MissingGrid(PostgresException exception)
        => new(MissingGridMessage, exception);
}
