// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Hosting.UnitTests.Infrastructure.Middleware;

public sealed class RequestTelemetryClassifierWave3Tests
{
    [UnitTheory]
    [InlineData("POST", "/rest/services/Routing/NAServer/FindRoutes/execute", "solveRoute")]
    [InlineData("GET", "/rest/services/Routing/NAServer/FindRoutes/execute", "solveRoute")]
    [InlineData("POST", "/rest/services/Routing/NAServer/GenerateServiceAreas/execute", "solveServiceArea")]
    [InlineData("GET", "/rest/services/Routing/NAServer/GenerateServiceAreas/execute", "solveServiceArea")]
    [InlineData("POST", "/rest/services/Routing/GPServer/FindRoutes/execute", "solveRoute")]
    [InlineData("POST", "/rest/services/Routing/GPServer/GenerateServiceAreas/execute", "solveServiceArea")]
    [InlineData("POST", "/services/Routing/GPServer", "execute")]
    [InlineData("GET", "/rest/services/Routing/GPServer", "serviceInfo")]
    [InlineData("GET", "/rest/services/TestService/GPServer/geometry.buffer/execute", "unknown")]
    public void Route4_ResolveOperation_ClassifiesAnonymousRoutingWebToolsAndSoapExecute(
        string method,
        string path,
        string expectedOperation)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;

        RequestTelemetryClassifier.ResolveOperation(context).Should().Be(expectedOperation);
    }
}
