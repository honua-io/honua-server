// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Exceptions;

public sealed class ServiceUnavailableException : InvalidOperationException
{
    public int? RetryAfterSeconds { get; }
    internal bool IsDatabaseConnectionCircuitOpen { get; }

    internal static ServiceUnavailableException ForDatabaseConnectionCircuit(Exception innerException, int retryAfterSeconds)
        => new(innerException, retryAfterSeconds);

    private ServiceUnavailableException(Exception innerException, int retryAfterSeconds)
        : base("Database connection failed.", innerException)
    {
        RetryAfterSeconds = retryAfterSeconds;
        IsDatabaseConnectionCircuitOpen = true;
    }

    public ServiceUnavailableException()
    {
    }

    public ServiceUnavailableException(string message)
        : base(message)
    {
    }

    public ServiceUnavailableException(string message, int retryAfterSeconds)
        : base(message)
    {
        RetryAfterSeconds = retryAfterSeconds;
    }

    public ServiceUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
