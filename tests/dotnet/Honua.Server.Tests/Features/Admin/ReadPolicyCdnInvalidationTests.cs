// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class ReadPolicyCdnInvalidationTests : IAsyncLifetime
{
    private const string AdminPassword = "read-policy-cdn-admin-key";
    private const string RowPolicies = "/api/v1/admin/rls-policies";
    private const string FieldMasks = "/api/v1/admin/field-mask-policies";
    private const string RowPolicyBody = """{"role":"*","service":"*","layer":"*","attribute":"category","claimType":"category"}""";
    private const string FieldMaskBody = """{"role":"*","service":"*","layer":"*","attribute":"description"}""";

    private readonly RecordingCdn _cdn = new();
    private readonly WebAppFixture _fixture;

    public ReadPolicyCdnInvalidationTests()
        => _fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<ICdnInvalidator>();
                services.AddSingleton<ICdnInvalidator>(_cdn);
            });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData(RowPolicies, CdnInvalidationOutcome.Submitted, "submitted")]
    [InlineData(FieldMasks, CdnInvalidationOutcome.Submitted, "submitted")]
    [InlineData(RowPolicies, CdnInvalidationOutcome.Failed, "failed")]
    [InlineData(FieldMasks, CdnInvalidationOutcome.Failed, "failed")]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/rls-policies")]
    [Endpoint("DELETE /api/v1/admin/rls-policies/{id}")]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    [Endpoint("DELETE /api/v1/admin/field-mask-policies/{id}")]
    public async Task ReadPolicyChange_WithACdn_InvalidatesEverythingAndReportsTheOutcome(
        string route, CdnInvalidationOutcome outcome, string reported)
    {
        _cdn.Outcome = outcome;
        using var admin = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

        using var content = new StringContent(PolicyBody(route), Encoding.UTF8, "application/json");
        _cdn.Clear();
        using var created = await admin.PostAsync(route, content);
        var createSubmissions = _cdn.Submissions;
        var payload = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.Created, payload);

        using var document = JsonDocument.Parse(payload);
        var policyId = document.RootElement.GetProperty("data").GetProperty("policyId").GetGuid();
        _cdn.Clear();
        using var deleted = await admin.DeleteAsync($"{route}/{policyId}");
        var deleteSubmissions = _cdn.Submissions;
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);

        using var assertions = new AssertionScope();
        AssertEverythingInvalidated("create", createSubmissions);
        AssertEverythingInvalidated("delete", deleteSubmissions);
        ReportedOutcome(created).Should().Be(reported, "create reports the purge");
        ReportedOutcome(deleted).Should().Be(reported, "delete reports the purge");
    }

    private static void AssertEverythingInvalidated(string operation, IReadOnlyList<string[]> submissions)
        => submissions.SelectMany(paths => paths).Should().Equal(CdnPaths.Everything, "{0} invalidates everything once", operation);

    private static string PolicyBody(string route) => route == RowPolicies ? RowPolicyBody : FieldMaskBody;

    private static string? ReportedOutcome(HttpResponseMessage response)
        => response.Headers.TryGetValues(CdnInvalidationService.ResultHeader, out var values) ? values.Single() : null;

    private sealed class RecordingCdn : ICdnInvalidator
    {
        private readonly ConcurrentQueue<string[]> _submissions = new();

        public CdnInvalidationOutcome Outcome { get; set; }

        public IReadOnlyList<string[]> Submissions => [.. _submissions];

        public void Clear() => _submissions.Clear();

        public Task<CdnInvalidationResult> InvalidateAsync(
            IReadOnlyCollection<string> paths,
            CancellationToken cancellationToken = default)
        {
            _submissions.Enqueue([.. paths]);
            return Task.FromResult(new CdnInvalidationResult(Outcome));
        }
    }
}
