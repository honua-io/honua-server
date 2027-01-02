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

        var v2Document = CreatePackage("Draft v2");
        v2Document.FormId = draftV1.FormId;
        var draftV2 = await CreateDraftAsync(v2Document);
        draftV2.Version.Should().Be(2);

        var editedV1Document = CreatePackage("Draft v1 edited");
        editedV1Document.FormId = draftV1.FormId;
        using var updateV1 = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/v1/admin/forms/{draftV1.FormId}/versions/1")
        {
            Content = JsonContent(editedV1Document)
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
}
