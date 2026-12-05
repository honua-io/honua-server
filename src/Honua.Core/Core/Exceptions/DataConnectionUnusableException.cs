// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Exceptions;

/// <summary>A registered data connection cannot be used for a reason the operator can fix.</summary>
public sealed class DataConnectionUnusableException : InvalidOperationException
{
    public DataConnectionUnusableException()
        : this(ConnectionFailureReason.Unknown)
    {
    }

    public DataConnectionUnusableException(string message)
        : base(message)
    {
    }

    public DataConnectionUnusableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public DataConnectionUnusableException(ConnectionFailureReason reason, Exception? innerException = null)
        : this(reason, ConnectionFailureDescriptions.Message(reason), innerException)
    {
    }

    // The message may name the connection for the server log; ClientMessage is the text safe to return.
    public DataConnectionUnusableException(ConnectionFailureReason reason, string message, Exception? innerException)
        : base(message, innerException)
    {
        Reason = reason;
    }

    public ConnectionFailureReason Reason { get; }

    public string ClientMessage => ConnectionFailureDescriptions.Message(Reason);
}
