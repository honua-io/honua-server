// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed class ImportTargetPublishedElsewhereException(string layerName) : InvalidOperationException(
    $"Layer '{layerName}' already publishes this table and does not belong to the requested service, so the rows were not changed. "
    + "Import into the service that owns the layer, or choose a new table name.");
