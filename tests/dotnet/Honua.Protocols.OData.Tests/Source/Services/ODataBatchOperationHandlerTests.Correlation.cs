// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Events;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.OData.Services;

public sealed partial class ODataBatchOperationHandlerTests
{
    [UnitTest]
    [Operation(Operations.ODataBatch)]
    public async Task BatchSideEffects_WhenMutationSharesIdWithEarlierGet_InvalidatesStorageLayerAndPublishesEvent()
    {
        var (sut, context, outputCacheStore, _, publisher) = CreateSut();
        var request = new ODataBatchRequest
        {
            Requests =
            [
                new ODataBatchRequestItem { Id = "2", Method = "GET", Url = "Layers(1)/Features" },
                new ODataBatchRequestItem { Id = "2", Method = "DELETE", Url = "Features(LayerId=1,ObjectId=10)" }
            ]
        };
        var response = new ODataBatchResponse
        {
            Responses =
            [
                new ODataBatchResponseItem { Id = "2", Status = 200 },
                new ODataBatchResponseItem { Id = "2", Status = 204, StorageLayerId = 7 }
            ]
        };

        await InvokeInvalidateCacheAsync(sut, context, request, response);
        await InvokePublishFeatureEventsAsync(sut, context, request, response);

        await outputCacheStore.Received().EvictByTagAsync("layer:7", Arg.Any<CancellationToken>());
        await publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(e => e.LayerId == 1 && e.ObjectId == 10L && e.Operation == "delete"),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.ODataBatch)]
    public async Task ParseMultipartBatchRequestAsync_FallbackIdAvoidsExplicitContentIdCollision()
    {
        var (sut, context, _, _, _) = CreateSut();
        const string payload =
            "--batch_1\r\n" +
            "Content-Type: application/http\r\n" +
            "Content-Transfer-Encoding: binary\r\n" +
            "Content-ID: 2\r\n\r\n" +
            "GET Layers(1)/Features HTTP/1.1\r\n\r\n" +
            "--batch_1\r\n" +
            "Content-Type: multipart/mixed;boundary=cs_1\r\n\r\n" +
            "--cs_1\r\n" +
            "Content-Type: application/http\r\n" +
            "Content-Transfer-Encoding: binary\r\n\r\n" +
            "DELETE Features(LayerId=1,ObjectId=10) HTTP/1.1\r\n\r\n" +
            "--cs_1--\r\n" +
            "--batch_1--\r\n";

        context.Request.ContentType = "multipart/mixed;boundary=batch_1";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));

        var parsed = await InvokeParseMultipartAsync(sut, context.Request);

        parsed.Should().NotBeNull();
        parsed!.Requests.Should().HaveCount(2);
        parsed.Requests[0].Id.Should().Be("2");
        parsed.Requests[1].Id.Should().NotBe("2");
    }

    private static async Task<ODataBatchRequest?> InvokeParseMultipartAsync(
        ODataBatchOperationHandler sut,
        HttpRequest request)
    {
        var method = typeof(ODataBatchOperationHandler).GetMethod(
            "ParseMultipartBatchRequestAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);

        var task = (Task<(ODataBatchRequest? Request, string? Error)>)method!.Invoke(sut, [request, CancellationToken.None])!;
        var (parsed, _) = await task;
        return parsed;
    }
}
