// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormPackageEndpointsTests
{
    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("GET /api/v1/forms/{formId}/versions/{formVersion}")]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ReadAndSubmitForm_VersionThatCannotExist_IsNotFound(int formVersion)
    {
        var published = await PublishPackageAsync(CreatePackage("Impossible version"));
        using var submission = JsonContent($$"""{"formVersion":{{formVersion}},"operation":"create"}""");

        using var read = await _fixture.Client.GetAsync($"/api/v1/forms/{published.FormId}/versions/{formVersion}");
        using var submit = await _fixture.Client.PostAsync($"/api/v1/forms/{published.FormId}/submissions", submission);

        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        submit.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/forms/{formId}/versions/{formVersion}")]
    [InlineData("GET", "", HttpStatusCode.NotFound)]
    [InlineData("PUT", "", HttpStatusCode.Conflict)]
    [InlineData("POST", "/validate", HttpStatusCode.NotFound)]
    [InlineData("POST", "/publish", HttpStatusCode.NotFound)]
    [InlineData("POST", "/reopen", HttpStatusCode.NotFound)]
    public async Task AdministerForm_VersionZero_IsAnsweredLikeAnUnknownVersion(string method, string action, HttpStatusCode expected)
    {
        var published = await PublishPackageAsync(CreatePackage("Impossible version"));
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/v1/admin/forms/{published.FormId}/versions/0{action}");
        request.Headers.TryAddWithoutValidation("If-Match", published.ETag);
        if (method == "PUT")
        {
            request.Content = JsonContent(CreatePackage("Impossible version"));
        }

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(expected);
    }
}
