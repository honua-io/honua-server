// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Domain;

public sealed class OgcApiFeaturesTargetSourceConflictException : InvalidOperationException
{
    public OgcApiFeaturesTargetSourceConflictException(string schema, string table)
        : this(CreateSafeMessage($"{schema}.{table}"))
    {
    }

    private OgcApiFeaturesTargetSourceConflictException(string message)
        : base(message)
    {
    }

    public const string Code = OgcApiFeaturesImportErrorCodes.TargetSourceConflict;

    // A moved source keeps its collection, so accepting a move cannot resolve this conflict.
    public static OgcApiFeaturesTargetSourceConflictException ForAnotherCollection(string schema, string table)
        => new($"Target table '{schema}.{table}' already contains features imported from a different collection. Choose a distinct targetTable.");

    public static string CreateSafeMessage(string target)
        => $"Target table '{target}' already contains features imported from a different source. Choose a distinct targetTable, or set acceptMovedSource=true if the same collection has moved to a new address.";
}
