// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Domain;

// The database predates the first release that supports upgrades, so no migration may run on it.
public sealed class DatabaseUpgradeNotSupportedException : InvalidOperationException
{
    public const string ErrorCode = "schema_upgrade_unsupported";

    public DatabaseUpgradeNotSupportedException(string firstUpgradableRelease)
        : base($"{ErrorCode}: this database was last written by a release earlier than {firstUpgradableRelease}, and " +
            "releases that old cannot be upgraded. Nothing was changed. Install this release with a new, empty " +
            "database, or start the release that created this database again. See 'Releases that cannot be upgraded' " +
            "in Upgrade and roll back.")
    {
    }
}
