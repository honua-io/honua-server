// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Validation)]
public sealed class LayerFieldConfigurationOmittedCollectionsTests
{
    private static readonly MethodInfo ValidateRequestMethod =
        typeof(AdminLayerFieldConfigurationEndpoints).GetMethod(
            "ValidateRequest",
            BindingFlags.NonPublic | BindingFlags.Static)!;

    [UnitTheory]
    [InlineData("{}")]
    [InlineData("""{"fields":null}""")]
    public void ValidateRequest_OmittedOrNullFields_ReturnsValidationMessageInsteadOfNullReference(string json)
    {
        var request = JsonSerializer.Deserialize(
            json,
            LayerFieldConfigurationJsonContext.Default.LayerFieldConfigurationUpdateRequest)!;
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res.1", Name = "layer1" },
            Type = MetadataV2ObjectType.Table
        };

        request.Fields.Should().NotBeNull();
        var error = (string?)ValidateRequestMethod.Invoke(null, [1, resource, request]);
        error.Should().Be("At least one field configuration update is required.");
    }
}
