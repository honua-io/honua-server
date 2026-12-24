// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormPackageEndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_UpdateToARowOnlyASiblingLayerHides_IsWritten()
    {
        const string changedName = "Changed beside a filtered layer";
        var stored = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Stored beside a filtered layer");
        _fixture.HideRowsThroughASiblingLayer();
        var published = await PublishPackageAsync(CreateUpdateOnlyPackage("Sibling filter"));
        var submission = CreateSubmission("layer-filter-1", changedName, FormSubmissionOperations.Update, targetFeatureId: stored);

        var accepted = await SubmitAsync(published, submission, HttpStatusCode.OK);

        accepted.Status.Should().Be("accepted");
        (await ScalarAsync($"SELECT attributes->>'name' FROM \"{_fixture.CurrentSchema}\".features WHERE objectid = {stored}"))
            .Should().Be(changedName);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_UpdateToARowTheLayerHides_IsRejectedAsNotFound()
    {
        const string changedName = "Changed behind the filter";
        var stored = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Stored behind the filter");
        _fixture.HideRowsThroughTheTestLayer();
        var published = await PublishPackageAsync(CreateUpdateOnlyPackage("Own filter"));
        var submission = CreateSubmission("layer-filter-2", changedName, FormSubmissionOperations.Update, targetFeatureId: stored);

        var rejected = await SubmitAsync(published, submission, HttpStatusCode.BadRequest);

        rejected.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetFeatureNotFound");
        await AssertNothingWrittenAsync(changedName);
    }

    [IntegrationTheory]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    [InlineData(FormSubmissionOperations.Update)]
    [InlineData(FormSubmissionOperations.Delete)]
    public async Task SubmitForm_HiddenRowOnALayerWithoutEditRules_IsRejectedAsNotFound(string operation)
    {
        const string storedName = "Stored behind the filter without rules";
        var stored = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, storedName);
        _fixture.HideRowsThroughTheTestLayer();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, static resource => resource with
        {
            AttributeRules = [],
            ContingentValueGroups = [],
            Subtypes = null,
            OwnerEditPolicy = null,
        });
        var published = await PublishPackageAsync(CreatePackageThatAllows("Own filter without rules", operation));
        var submission = CreateSubmission($"layer-filter-{operation}", "Changed", operation, targetFeatureId: stored);

        var rejected = await SubmitAsync(published, submission, HttpStatusCode.BadRequest);

        rejected.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetFeatureNotFound");
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, storedName)).Should().Be(1);
    }
}
