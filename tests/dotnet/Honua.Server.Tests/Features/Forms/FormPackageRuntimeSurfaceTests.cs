// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Asp.Versioning;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.Server.Features.Forms;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Forms;

public sealed class FormPackageRuntimeSurfaceTests
{
    [UnitTest]
    public void MapFormPackageRuntimeEndpoints_MapsPublicFormRoutesWithoutAdminRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.AddApiVersioning(options => options.DefaultApiVersion = new ApiVersion(1, 0));
        builder.Services.AddSingleton(Substitute.For<IFormPackageStore>());
        var app = builder.Build();

        app.MapFormPackageRuntimeEndpoints();

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty)
            .ToArray();

        routes.Should().Contain(route => route.EndsWith("/forms/{formId}", StringComparison.Ordinal));
        routes.Should().Contain(route => route.EndsWith("/forms/{formId}/submissions", StringComparison.Ordinal));
        routes.Should().NotContain(route => route.Contains("/admin/forms", StringComparison.Ordinal));
    }
}
