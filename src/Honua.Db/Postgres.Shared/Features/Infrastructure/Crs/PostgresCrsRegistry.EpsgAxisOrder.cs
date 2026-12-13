// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.Infrastructure.Crs;

internal sealed partial class PostgresCrsRegistry
{
    internal static AxisOrder? ResolveOfficialEpsgAxisOrder(int epsgCode)
        => EpsgAxisOrderCatalog.ResolveOfficialEpsgAxisOrder(epsgCode);
}
