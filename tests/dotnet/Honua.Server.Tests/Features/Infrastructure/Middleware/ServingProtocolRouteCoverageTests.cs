// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

[Protocol(TestProtocols.TestQuality)]
public sealed partial class ServingProtocolRouteCoverageTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ResolveServingProtocol_EveryRegisteredProtocolRoute_IsClassified()
    {
        var protocolPaths = EndpointRegistry.All
            .Select(static endpoint => RouteParameter().Replace(endpoint.Path, "1"))
            .Where(static path => ProtocolRoute().IsMatch(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        protocolPaths.Should().Contain("/ogc/styles");
        protocolPaths.Should().Contain("/rest/services/1/VersionManagementServer");
        protocolPaths
            .Where(static path => RequestTelemetryClassifier.ResolveServingProtocol(new PathString(path)) is null)
            .Should().BeEmpty("an unclassified protocol route is missing from the serving error-rate and latency metrics");
    }

    [GeneratedRegex(@"\{[^{}]+\}")]
    private static partial Regex RouteParameter();

    [GeneratedRegex(
        @"^/(ogc|collections|edr|elevation|mcp|odata|scenes|sta|stac|static|terrain|tiles|wfs|wps)(/|$)|^/rest/services/.+Server(/|$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex ProtocolRoute();
}
