// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Domain;

public sealed class OgcApiFeaturesTargetSourceConflictException(string schema, string table)
    : InvalidOperationException(CreateSafeMessage($"{schema}.{table}"))
{
    public const string Code = OgcApiFeaturesImportErrorCodes.TargetSourceConflict;

    public static string CreateSafeMessage(string target)
        => $"Target table '{target}' already contains features imported from a different source. Choose a distinct targetTable, or set acceptMovedSource=true if the same collection has moved to a new address.";
}
