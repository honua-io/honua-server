// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

public static class ImportFailureCodes
{
    public const string ServerFault = "import.server_fault";

    public const string TargetHasDependencies = "IMPORT_TARGET_HAS_DEPENDENCIES";

    public const string TargetIdsExhausted = "import.target_ids_exhausted";

    public const string SourceUnreadable = "import.source_unreadable";

    // A replace that lost rows leaves the earlier table as it was.
    public const string ReplaceNotApplied = "import.replace_not_applied";

    public const string PublishedLayerNotRefreshed = "import.published_layer_not_refreshed";

    public const string PublishedLayerNotRefreshedMessage =
        "The rows were imported, but a layer published from this table could not be refreshed "
        + "and still serves the previous data. Refresh the layer to retry.";

    public static ImportResult WithPublishedLayerNotRefreshed(ImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result with
        {
            Success = false,
            ErrorCode = PublishedLayerNotRefreshed,
            ErrorMessage = PublishedLayerNotRefreshedMessage,
        };
    }

    public static ImportFailureKind KindOf(ImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.ErrorCode switch
        {
            ImportTableOwnershipException.Code or ImportValidationErrorCodes.TargetExists
                or ImportValidationErrorCodes.TargetPublishedElsewhere or TargetHasDependencies or TargetIdsExhausted => ImportFailureKind.Conflict,
            ServerFault or PublishedLayerNotRefreshed => ImportFailureKind.ServerFault,
            _ => ImportFailureKind.Unimportable,
        };
    }
}
