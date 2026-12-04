// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

public static class ImportFailureCodes
{
    public const string ServerFault = "import.server_fault";

    public const string TargetHasDependencies = "IMPORT_TARGET_HAS_DEPENDENCIES";

    public const string TargetIdsExhausted = "import.target_ids_exhausted";

    public static ImportFailureKind KindOf(ImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.ErrorCode switch
        {
            ImportTableOwnershipException.Code or ImportValidationErrorCodes.TargetExists or TargetHasDependencies
                or TargetIdsExhausted => ImportFailureKind.Conflict,
            ServerFault => ImportFailureKind.ServerFault,
            _ => ImportFailureKind.Unimportable,
        };
    }
}
