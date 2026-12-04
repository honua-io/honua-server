// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services.FileGdb;

// Stands in for a geometry field whose bytes were cut short, so the row is reported rather than read as NULL.
internal sealed class GdbTruncatedGeometry
{
    public const string Reason = "the geometry is longer than the row that holds it";

    public static readonly GdbTruncatedGeometry Instance = new();

    private GdbTruncatedGeometry()
    {
    }
}
