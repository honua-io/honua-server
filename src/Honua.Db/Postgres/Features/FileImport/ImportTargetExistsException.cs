// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed class ImportTargetExistsException() : InvalidOperationException(SafeMessage)
{
    public const string SafeMessage =
        "A table with this name already exists. Choose a new table name, or ask for the rows to be appended to it or to replace its rows.";
}
