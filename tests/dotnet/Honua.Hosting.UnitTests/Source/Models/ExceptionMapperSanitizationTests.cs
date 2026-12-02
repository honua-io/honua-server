// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.TestKit.Attributes;

namespace Honua.Hosting.UnitTests.Source.Models;

[SecurityTest]
public sealed class ExceptionMapperSanitizationTests
{
    [UnitTest]
    public void Map_CqlArgumentException_StripsSystemTypesExceptionWordAndCollapsesWhitespace()
    {
        var exception = new ArgumentException(
            "CQL parse failed: System.InvalidOperationException    unexpected   token   in   Exception   clause");

        var mapped = ExceptionMapper.Map(exception);

        mapped.StatusCode.Should().Be(400);
        mapped.Detail.Should().Be("Invalid CQL filter syntax: unexpected token in clause");
    }

    [UnitTest]
    public void Map_CqlArgumentExceptionWithOversizedDetail_TruncatesOutput()
    {
        var longToken = new string('a', 500);
        var exception = new ArgumentException($"CQL parse failed: {longToken}");

        var mapped = ExceptionMapper.Map(exception);

        mapped.StatusCode.Should().Be(400);
        mapped.Detail.Should().StartWith("Invalid CQL filter syntax: ");
        mapped.Detail.Should().EndWith("...");
        mapped.Detail.Length.Should().BeLessThanOrEqualTo(240);
    }

    [UnitTest]
    public void GeneratedRegexes_EnforceFiniteMatchTimeout()
    {
        ExceptionMapper.SystemTypeNameRegex().MatchTimeout.Should().NotBe(Regex.InfiniteMatchTimeout);
        ExceptionMapper.SystemTypeNameRegex().MatchTimeout.Should().BeGreaterThan(TimeSpan.Zero);
        ExceptionMapper.WhitespaceRunRegex().MatchTimeout.Should().NotBe(Regex.InfiniteMatchTimeout);
        ExceptionMapper.WhitespaceRunRegex().MatchTimeout.Should().BeGreaterThan(TimeSpan.Zero);
    }
}
