// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Pipelines;
using FluentAssertions;
using Honua.Infrastructure.Grpc;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class GrpcBodyLimitRefusalTests
{
    [UnitTest]
    public async Task HandleAsync_RequestEnds_CompletesTheReaderItCreated()
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream([1, 2, 3]);
        var original = context.Request.BodyReader;
        PipeReader? handed = null;

        await BodyLimitRefusal.HandleAsync(context, async request =>
        {
            handed = request.Request.BodyReader;
            var read = await handed.ReadAsync();
            read.Buffer.Length.Should().Be(3);
        });

        handed.Should().NotBeSameAs(original);
        FluentActions.Invoking(() => handed!.TryRead(out _)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => original.TryRead(out _)).Should().NotThrow();
    }
}
