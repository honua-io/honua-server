// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Io.Export.Writers;

internal sealed class ShapefileExportRefusedException : InvalidOperationException
{
    public ShapefileExportRefusedException(string message)
        : base(message)
    {
    }

    public ShapefileExportRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
