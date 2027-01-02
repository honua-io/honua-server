// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.Protocols.OData.UnitTests;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
public sealed class ODataContextAndBatchBoundsTests
{
    [UnitTest]
    public void BuildContextSelection_SelectAndExpandOverride_UsesExpandedSegmentAndDeduplicates()
    {
        var result = ODataContextSelection.BuildContextSelection(
            "name,rel,NAME,*",
            "rel($select=id,code),REL($select=other)");

        result.Should().Be("name,rel(id,code)");
    }

    [UnitTest]
    public void BuildContextSelection_ManyDuplicateExpandSegments_CompletesLinearly()
    {
        var expand = string.Join(",", Enumerable.Repeat("a", 50_000));

        var result = ODataContextSelection.BuildContextSelection("name", expand);

        result.Should().Be("name,a()");
    }

    [UnitTest]
    public void OrderRequestsByDependencies_InvalidChainWithDuplicateDependsOn_FailsWholeChainLinearly()
    {
        var requests = BuildInvalidChain(length: 500, duplicates: 5_000);

        var result = ODataBatchHandler.OrderRequestsByDependencies(requests, []);

        result.OrderedRequests.Should().BeEmpty();
        result.ErrorsById.Should().HaveCount(501);
        result.ErrorsById["dup"].Body.Should().BeOfType<ODataError>().Which.Error.Message.Should().Contain("invalid request id");
    }

    [UnitTest]
    public void OrderRequestsByDependencies_ValidChain_OrdersDependenciesBeforeDependents()
    {
        ImmutableArray<ODataBatchRequestItem> requests =
        [
            new() { Id = "c", Method = "GET", Url = "Features", DependsOn = ["b", "b"] },
            new() { Id = "b", Method = "GET", Url = "Features", DependsOn = ["a"] },
            new() { Id = "a", Method = "GET", Url = "Features" }
        ];

        var result = ODataBatchHandler.OrderRequestsByDependencies(requests, []);

        result.ErrorsById.Should().BeEmpty();
        result.OrderedRequests.Select(static r => r.Id).Should().Equal("a", "b", "c");
    }

    [UnitTheory]
    [InlineData("""{"requests":[{"id":null,"atomicityGroup":"g1","method":"PATCH","url":"Layers(1)/Features(5)","body":{"Attributes":{"name":"x"}}}]}""")]
    [InlineData("""{"requests":[{"id":"1","method":"POST","url":"Layers(1)/Features","body":{"Attributes":{"name":"ok"}}},{"id":"2","method":"GET","url":null}]}""")]
    [InlineData("""{"requests":[{"id":"1","method":"POST","url":"Layers(1)/Features","body":{"Attributes":{"name":"ok"}}},{"id":"2","method":"","url":"Layers(1)/Features"}]}""")]
    public async Task HandleBatchRequestAsync_NullOrEmptyIdMethodOrUrl_ReturnsBadRequestWithoutWrites(string batchJson)
    {
        var reader = Substitute.For<IFeatureReader>();
        var writer = Substitute.For<IFeatureWriter>();
        var handler = AuditFixODataBatch4Tests.CreateBatchHandler(reader, writer);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddLogging()
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                .BuildServiceProvider()
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/odata/$batch";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(batchJson));
        context.Response.Body = new MemoryStream();

        var result = await handler.HandleBatchRequestAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await writer.DidNotReceiveWithAnyArgs().ApplyEditsAsync(default, default!, default);
        await writer.DidNotReceiveWithAnyArgs().CreateAsync(default, default, default);
        await writer.DidNotReceiveWithAnyArgs().UpdateAsync(default, default, default);
    }

    private static ImmutableArray<ODataBatchRequestItem> BuildInvalidChain(int length, int duplicates)
    {
        var builder = ImmutableArray.CreateBuilder<ODataBatchRequestItem>(length + 1);
        for (var i = 0; i < length; i++)
        {
            var dep = i == length - 1 ? "missing" : $"r{i + 1}";
            builder.Add(new ODataBatchRequestItem { Id = $"r{i}", Method = "GET", Url = "Features", DependsOn = [dep] });
        }

        builder.Add(new ODataBatchRequestItem
        {
            Id = "dup",
            Method = "GET",
            Url = "Features",
            DependsOn = Enumerable.Repeat("r0", duplicates).ToArray()
        });
        return builder.MoveToImmutable();
    }
}
