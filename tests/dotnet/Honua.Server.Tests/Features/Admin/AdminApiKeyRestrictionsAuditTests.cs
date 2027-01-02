// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApiKeyManagement)]
public sealed class AdminApiKeyRestrictionsAuditTests
{
    private const string AdminPassword = "api-key-restriction-audit-bootstrap";
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/admin/api-keys/{id}/restrictions")]
    public async Task UpdateRestrictions_WhenAuditWriteFails_RollsBackPreviousRestrictions()
    {
        var failingAudit = Substitute.For<IAuditLog>();
        failingAudit.IsPersisted.Returns(true);
        failingAudit.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>(null));
        await using var auditFixture = CreateAuditTestFixture(failingAudit);
        await auditFixture.InitializeAsync();
        using var admin = auditFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        var store = auditFixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await store.CreateAsync(
            "audit-rollback-key", ["admin:read"], null, new AdminApiKeyIssuer("test"),
            new AdminApiKeyRestrictions(["https://allowed.example.com"], ["203.0.113.0/24"]), CancellationToken.None);

        using var response = await admin.PatchAsJsonAsync(
            $"/api/v1/admin/api-keys/{created.Record.Id}/restrictions",
            new UpdateAdminApiKeyRestrictionsRequest { AllowedReferrers = [], AllowedIpRanges = [] },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var after = await store.GetAsync(created.Record.Id, CancellationToken.None);
        Assert.Equal(["https://allowed.example.com"], after!.AllowedReferrers);
        Assert.Equal(["203.0.113.0/24"], after.AllowedIpRanges);
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/admin/api-keys/{id}/restrictions")]
    public async Task UpdateRestrictions_WhenAuditWriteSucceeds_RecordsBeforeAndAfterCounts()
    {
        var recorded = new List<AuditEvent>();
        var recordingAudit = Substitute.For<IAuditLog>();
        recordingAudit.IsPersisted.Returns(true);
        recordingAudit.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                recorded.Add(callInfo.Arg<AuditEvent>());
                return Task.FromResult<string?>("audit-1");
            });
        await using var auditFixture = CreateAuditTestFixture(recordingAudit);
        await auditFixture.InitializeAsync();
        using var admin = auditFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        var store = auditFixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await store.CreateAsync(
            "audit-counts-key", ["admin:read"], null, new AdminApiKeyIssuer("test"),
            new AdminApiKeyRestrictions(["https://allowed.example.com"], ["203.0.113.0/24"]), CancellationToken.None);

        using var response = await admin.PatchAsJsonAsync(
            $"/api/v1/admin/api-keys/{created.Record.Id}/restrictions",
            new UpdateAdminApiKeyRestrictionsRequest
            {
                AllowedReferrers = ["https://a.example.com", "https://b.example.com"],
                AllowedIpRanges = [],
            },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var restrictionAudit = Assert.Single(recorded, e => e.Action == "admin.api_key.restrictions_updated");
        Assert.Equal(created.Record.Id.ToString("D"), restrictionAudit.ResourceId);
        Assert.DoesNotContain("a.example.com", restrictionAudit.Details ?? string.Empty, StringComparison.Ordinal);
        using var details = JsonDocument.Parse(restrictionAudit.Details!);
        Assert.Equal(1, details.RootElement.GetProperty("previousReferrerCount").GetInt32());
        Assert.Equal(1, details.RootElement.GetProperty("previousIpCount").GetInt32());
        Assert.Equal(2, details.RootElement.GetProperty("newReferrerCount").GetInt32());
        Assert.Equal(0, details.RootElement.GetProperty("newIpCount").GetInt32());
    }

    private static WebAppFixture CreateAuditTestFixture(IAuditLog auditLog) => new WebAppFixture()
        .UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        })
        .ConfigureServices(services =>
        {
            services.RemoveAll<IAuditLog>();
            services.AddSingleton(auditLog);
        });
}
