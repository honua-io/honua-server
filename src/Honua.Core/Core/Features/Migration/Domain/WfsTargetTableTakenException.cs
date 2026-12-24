// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Domain;

public sealed class WfsTargetTableTakenException(string schema, string table)
    : InvalidOperationException($"Another import filled target table '{schema}.{table}' from a different source while this import was starting. Run this import again.")
{
    public const string Code = "ogc_wfs.target_table_taken";
}
