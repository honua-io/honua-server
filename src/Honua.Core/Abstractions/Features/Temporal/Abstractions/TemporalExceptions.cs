// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Temporal.Abstractions;

public sealed class TemporalLayerNotFoundException : Exception
{
    public TemporalLayerNotFoundException(string message) : base(message)
    {
    }
}

public sealed class TemporalNotSupportedException : Exception
{
    public TemporalNotSupportedException(string message) : base(message)
    {
    }
}

public sealed class TemporalValidationException : Exception
{
    public TemporalValidationException(string message) : base(message)
    {
    }
}

public sealed class TemporalRollbackNotPermittedException : Exception
{
    public TemporalRollbackNotPermittedException(string message) : base(message)
    {
    }
}

// The message reaches the operator through the job status.
public sealed class TemporalRollbackIncompleteException : Exception
{
    public TemporalRollbackIncompleteException(string message) : base(message)
    {
    }

    public TemporalRollbackIncompleteException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
