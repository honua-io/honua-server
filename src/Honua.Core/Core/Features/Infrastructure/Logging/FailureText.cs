// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;

namespace Honua.Core.Features.Infrastructure.Logging;

// Texts that a job, an import or an agent answer may show for a failure.
public static class FailureText
{
    // Names the exception type, never its message, so the reader can find the matching log line.
    public static string Unexpected(string outcome, Exception exception)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        ArgumentNullException.ThrowIfNull(exception);
        return $"{outcome} ({KindOf(exception)}).";
    }

    // The type of a database exception names the driver, which the reader does not need.
    public static string KindOf(Exception exception) => exception is DbException ? "DatabaseError" : exception.GetType().Name;
}
