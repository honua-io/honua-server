// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormSubmissionServiceTests
{
    [UnitTest]
    public async Task SubmitAsync_CreateOnLayerWithGlobalId_StoresAGeneratedGlobalId()
    {
        using var requestServices = CreateRequestServices();
        var store = new FakeFormPackageStore();
        var writer = new FakeFeatureWriter();
        var editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" };
        var service = CreateService(store, writer, new() { Editing = editing });
        var context = CreateContext(CreateSubmission("globalid-create"), requestServices);

        var result = await service.SubmitAsync(context, store.PackageVersion.FormId);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var batch = writer.LastBatch ?? throw new InvalidOperationException("The create did not reach the writer.");
        batch.Creates.Should().ContainSingle();
        batch.Creates[0].Attributes.Should().ContainKey("globalid");
        Guid.TryParse(batch.Creates[0].Attributes["globalid"] as string, out _).Should().BeTrue();
    }
}
