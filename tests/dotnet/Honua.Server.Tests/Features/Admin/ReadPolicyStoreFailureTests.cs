// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class ReadPolicyStoreFailureTests : IAsyncLifetime
{
    private const string AdminPassword = "read-policy-store-admin-key";
    private const string StoreFailure = "The store is not ready.";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        })
        .ConfigureServices(services =>
        {
            var rowPolicies = Substitute.For<IRlsPolicyStore>();
            rowPolicies.CreatePolicyAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException(StoreFailure));
            var fieldMasks = Substitute.For<IFieldMaskPolicyStore>();
            fieldMasks.CreatePolicyAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException(StoreFailure));
            services.RemoveAll<IRlsPolicyStore>();
            services.RemoveAll<IFieldMaskPolicyStore>();
            services.AddSingleton(rowPolicies);
            services.AddSingleton(fieldMasks);
        });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("/api/v1/admin/rls-policies", """{"role":"*","service":"*","layer":"*","attribute":"category","claimType":"category"}""")]
    [InlineData("/api/v1/admin/field-mask-policies", """{"role":"*","service":"*","layer":"*","attribute":"description"}""")]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/rls-policies")]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    public async Task CreatePolicy_StoreFails_AnswersAServerErrorWithoutTheStoreText(string route, string body)
    {
        using var admin = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await admin.PostAsync(route, content);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(StoreFailure);
    }
}
