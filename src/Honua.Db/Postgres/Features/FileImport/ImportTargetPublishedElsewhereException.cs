// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed class ImportTargetPublishedElsewhereException(string layerName) : InvalidOperationException(
    $"Layer '{layerName}' in another service already publishes this table, so its rows were not changed. "
    + "Import into that service, or choose a new table name.");
