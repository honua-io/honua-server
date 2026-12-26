// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using FluentAssertions.Execution;
using Grpc.Core;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

internal sealed record RefusedMessage(string Method, byte[] Content, string Refusal);

internal static class GrpcRefusal
{
    // A refused message is counted without creating its entries.
    private const long RefusalAllocationLimit = 1024 * 1024;

    public static void ShouldRefuse<TRequest>(RegisteredRequestParser parser, RefusedMessage message)
        where TRequest : class
    {
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        string? actual = null;
        try
        {
            _ = parser.Parse<TRequest>(message.Method, message.Content);
        }
        catch (RpcException exception)
        {
            actual = exception.Status.Detail;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        using var scope = new AssertionScope();
        actual.Should().Be(message.Refusal);
        allocated.Should().BeLessThan(RefusalAllocationLimit);
    }
}
