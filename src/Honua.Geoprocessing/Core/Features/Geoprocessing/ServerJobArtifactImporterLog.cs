// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing;

internal static partial class ServerJobArtifactImporterLog
{
    [LoggerMessage(8241, LogLevel.Warning, "Published layers of {Schema}.{Table} were not refreshed after a job artifact import")]
    public static partial void PublishedLayersNotRefreshed(ILogger logger, Exception exception, string schema, string table);
}
