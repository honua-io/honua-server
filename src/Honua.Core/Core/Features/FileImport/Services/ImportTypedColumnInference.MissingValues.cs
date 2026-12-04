// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services;

// Spreadsheet exports mark missing numbers with tokens such as N/A; a typed column stores them as empty.
internal sealed partial class ImportTypedColumnInference
{
    internal static readonly IReadOnlySet<string> MissingValueMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "NA", "N/A", "#N/A", "NULL", "NaN", "-", "--", "."
    };
}
