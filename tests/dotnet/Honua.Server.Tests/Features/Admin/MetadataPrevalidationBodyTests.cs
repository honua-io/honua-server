// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Server.Features.Admin;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class MetadataPrevalidationBodyTests
{
    public static TheoryData<IOException, int> UnreadableBodies => new()
    {
        { new IOException("The client reset the request stream."), StatusCodes.Status400BadRequest },
        { new BadHttpRequestException("Unexpected end of request content."), StatusCodes.Status400BadRequest },
        { new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge), StatusCodes.Status413PayloadTooLarge },
    };

    [UnitTheory]
    [MemberData(nameof(UnreadableBodies))]
    public async Task Prevalidate_BodyCannotBeRead_IsNotLoggedAsAServerError(IOException failure, int expectedStatus)
    {
        using var logs = new LogEventCapture();
        await using var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logs))
            .BuildServiceProvider();
        var body = Substitute.For<Stream>();
        body.CanRead.Returns(true);
        body.ReadAsync(default(Memory<byte>), default).ReturnsForAnyArgs(ValueTask.FromException<int>(failure));
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Body = body;

        var answer = await MetadataPrevalidationEndpoints.HandlePrevalidate(
            Substitute.For<IMetadataCompatibilityPrevalidationService>(), context);

        Assert.Equal(expectedStatus, Assert.IsAssignableFrom<IStatusCodeHttpResult>(answer).StatusCode);
        Assert.DoesNotContain(logs.Events, static entry => entry.Exception is not null);
    }
}
