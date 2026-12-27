// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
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
