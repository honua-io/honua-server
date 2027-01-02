// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormPackageEndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/forms")]
    [Endpoint("PUT /api/v1/admin/forms/{formId}/versions/{formVersion}")]
    [Endpoint("GET /api/v1/admin/forms/{formId}")]
    public async Task UpdateDraft_OnOlderDraftVersion_DoesNotRollBackCurrentDraftVersion()
    {
        var draftV1 = await CreateDraftAsync(CreatePackage("Draft v1"));
        draftV1.Version.Should().Be(1);

        var draftV2 = await CreateDraftAsync(CreateRevision(draftV1.FormId, "Draft v2"));
        draftV2.Version.Should().Be(2);

        using var updateV1 = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/v1/admin/forms/{draftV1.FormId}/versions/1")
        {
            Content = JsonContent(CreateRevision(draftV1.FormId, "Draft v1 edited"))
        };
        updateV1.Headers.TryAddWithoutValidation("If-Match", draftV1.ETag);
        using var response = await _fixture.Client.SendAsync(updateV1);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var current = await GetJsonAsync(
            $"/api/v1/admin/forms/{draftV1.FormId}",
            FormPackageJsonContext.Default.FormPackageVersion);
        current.Version.Should().Be(2);

        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IFormPackageStore>();
        var currentDraft = await store.GetCurrentVersionAsync(draftV1.FormId, FormPackageStatus.Draft);
        currentDraft.Should().NotBeNull();
        currentDraft!.Version.Should().Be(2);
    }

    private static FormPackageDocument CreateRevision(string formId, string title)
    {
        var package = CreatePackage(title);
        return new FormPackageDocument
        {
            FormId = formId,
            Title = package.Title,
            Target = package.Target,
            Sections = package.Sections,
            Fields = package.Fields
        };
    }
}
