// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;

namespace Honua.Infrastructure.Authentication;

// The authority behind a stored admin session could not answer, so the session is neither confirmed nor refused.
internal sealed class AdminSessionVerificationUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// Marks a request whose admin session could not be verified: it is anonymous, but the session is kept for a retry.
internal static class AdminSessionVerificationOutage
{
    private const string RequestItemKey = "Honua.AdminAuth.SessionVerificationOutage";
    private const int RetryAfterSeconds = 5;

    public static void Mark(HttpContext context) => context.Items[RequestItemKey] = true;

    public static void ThrowIfMarked(HttpContext context)
    {
        if (context.Items.ContainsKey(RequestItemKey))
        {
            throw new ServiceUnavailableException("The admin session could not be verified.", RetryAfterSeconds);
        }
    }
}
