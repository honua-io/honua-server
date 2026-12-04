// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcCoverageImportService
{
    // The per-coverage timeout is the only cancellation that reaches here; the caller's own is rethrown.
    private static string FailureKindOf(Exception exception) => exception switch
    {
        OperationCanceledException => CoverageImportFailureKinds.SourceTimedOut,
        HttpRequestException or HttpIOException => CoverageImportFailureKinds.SourceUnavailable,
        InvalidDataException => CoverageImportFailureKinds.UnimportableData,
        _ => CoverageImportFailureKinds.ServerFault,
    };

    private static string FailureMessage(Exception exception, int timeoutSeconds) => exception switch
    {
        OperationCanceledException => string.Create(
            CultureInfo.InvariantCulture, $"The source service did not send the coverage within {Math.Max(1, timeoutSeconds)} seconds."),
        HttpRequestException { StatusCode: { } status } => string.Create(
            CultureInfo.InvariantCulture, $"The source service answered HTTP {(int)status} for the coverage."),
        HttpRequestException or HttpIOException => "The source service could not be reached or stopped sending the coverage.",
        InvalidDataException invalid => invalid.Message,
        _ => "The coverage could not be stored on this server.",
    };
}
