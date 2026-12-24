// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Domain;

public sealed class WfsPublishedContractException(IEnumerable<string> differences) : InvalidOperationException(
    $"The feature type cannot be served by the layers published from its table, so the existing table was kept. {string.Join("; ", differences).TrimEnd('.')}. "
    + "Import it into a new table, or remove those layers first.")
{
    public const string Code = "ogc_wfs.published_layer_mismatch";
}
