// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class AdminOperationRequestContractTests
{
    [Theory]
    [InlineData("admin.layer.display.set", "minScale", "1:5000")]
    [InlineData("admin.layer.set-enabled", "enabled", "yes")]
    [InlineData("admin.layer.fields.set", "fields", "name")]
    [InlineData("admin.layer.fields.set", "fields", "{}")]
    public async Task Validate_ValueOfTheWrongType_IsRefusedByName(string operationId, string field, string value)
    {
        var validation = await ValidateAsync(operationId, field, value);

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().ContainSingle(message => message.StartsWith($"Parameter '{field}' must be"));
    }

    [Theory]
    [InlineData("admin.layer.display.set", "minScale", "5000")]
    [InlineData("admin.layer.display.set", "minScale", null)]
    [InlineData("admin.layer.set-enabled", "enabled", "false")]
    [InlineData("admin.layer.fields.set", "fields", "[]")]
    public async Task Validate_ValueOfTheDeclaredType_IsAccepted(string operationId, string field, string? value)
        => (await ValidateAsync(operationId, field, value)).Messages.Should().NotContain(message => message.Contains("must be"));

    private static async Task<OperationValidation> ValidateAsync(string operationId, string field, string? value)
    {
        using var client = new HttpClient();
        return await CreateApi(operationId, client).ValidateAsync(new OperationRequest
        {
            OperationId = operationId,
            ConnectionId = "11111111-1111-1111-1111-111111111111",
            ServiceName = "roads",
            Parameters = new Dictionary<string, string?> { ["storageLayerId"] = "741", ["serviceLayerIndex"] = "7", [field] = value },
        });
    }
}
