// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Multidimensional.Abstractions;

public sealed class MultidimensionalCoverageReaderUnavailableException : InvalidOperationException
{
    public const string ProblemCode = "HONUA-COV-HDF-READER-NOT-ENABLED";

    public MultidimensionalCoverageReaderUnavailableException(string message)
        : base(message)
    {
    }
}

// The layout would require a whole-file read, so the reader refuses it.
public sealed class MultidimensionalCoverageUnsupportedLayoutException : InvalidOperationException
{
    public const string ProblemCode = "HONUA-COV-HDF-UNSUPPORTED-LAYOUT";

    public string Code { get; }

    public MultidimensionalCoverageUnsupportedLayoutException(string message)
        : this(ProblemCode, message)
    {
    }

    public MultidimensionalCoverageUnsupportedLayoutException(string message, Exception innerException)
        : this(ProblemCode, message, innerException)
    {
    }

    public MultidimensionalCoverageUnsupportedLayoutException(string code, string message)
        : base(message)
    {
        Code = string.IsNullOrWhiteSpace(code) ? ProblemCode : code;
    }

    public MultidimensionalCoverageUnsupportedLayoutException(string code, string message, Exception innerException)
        : base(message, innerException)
    {
        Code = string.IsNullOrWhiteSpace(code) ? ProblemCode : code;
    }
}
