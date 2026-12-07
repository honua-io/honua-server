// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Exceptions;

public sealed class DataConnectionInactiveException : Exception
{
    public const string ClientMessage =
        "The data connection behind this resource is inactive. An administrator must reactivate it before it can be served.";

    public DataConnectionInactiveException()
    {
    }

    public DataConnectionInactiveException(string message)
        : base(message)
    {
    }

    public DataConnectionInactiveException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
