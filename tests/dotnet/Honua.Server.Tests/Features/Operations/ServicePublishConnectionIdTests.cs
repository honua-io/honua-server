// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsPublishing;

// A publication is recorded against the connection id that layer deletion and listing look up.
public sealed class ServicePublishConnectionIdTests
{
    private static readonly Guid ImportedDataId = Guid.Parse("2a7c9e14-5b3d-4f60-8e21-9d4b6c0f3a85");

    private readonly ISecureConnectionRegistry _registry = Substitute.For<ISecureConnectionRegistry>();
    private readonly ISecureConnectionResolver _resolver = Substitute.For<ISecureConnectionResolver>();
    private readonly ILayerPublishingService _publishing = Substitute.For<ILayerPublishingService>();
    private readonly ServicePublishExecutor _executor;

    public ServicePublishConnectionIdTests()
    {
        _registry.GetConnectionByNameAsync("Imported data", Arg.Any<CancellationToken>())
            .Returns(new DataConnection { Name = "Imported data", ConnectionId = ImportedDataId, IsActive = true });
        _executor = new ServicePublishExecutor(
            _publishing,
            new ServicePublishConnections(_resolver, _registry),
            Substitute.For<IMetadataV2GraphProvider>(),
            TimeProvider.System);
    }

    [UnitTest]
    public async Task PrepareAsync_ConnectionName_IsReplacedByItsId()
    {
        var prepared = await _executor.PrepareAsync(Request("Imported data"), Context(), CancellationToken.None);

        prepared.ConnectionId.Should().Be(ImportedDataId.ToString("D"));
    }

    [UnitTest]
    public async Task PrepareAsync_ApprovedReplay_KeepsTheSealedConnection()
    {
        var replay = Context() with { ApprovedProposalId = "proposal-1" };

        var prepared = await _executor.PrepareAsync(
            Request(ImportedDataId.ToString("D")), replay, CancellationToken.None);

        prepared.ConnectionId.Should().Be(ImportedDataId.ToString("D"));
        await _registry.DidNotReceive().GetConnectionByNameAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ValidateAsync_UnknownConnectionName_IsRefusedNamingTheConnection()
    {
        var prepared = await _executor.PrepareAsync(Request("no such connection"), Context(), CancellationToken.None);

        var validation = await _executor.ValidateAsync(prepared, CancellationToken.None);

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().ContainSingle().Which.Should().Contain("'no such connection' is not a registered connection");
    }

    [UnitTest]
    public async Task ValidateAsync_RegisteredConnectionName_ValidatesAgainstThatConnection()
    {
        _resolver.ResolveConnectionStringAsync(ImportedDataId, Arg.Any<CancellationToken>()).Returns("Host=imported");
        _publishing.ValidateTableForPublishAsync("Host=imported", Arg.Any<TablePublishValidationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TablePublishValidationResult { IsValid = true, Status = "valid", Schema = "public", Table = "parcels", ServiceName = "parcels" });

        var validation = await _executor.ValidateAsync(Request("Imported data"), CancellationToken.None);

        validation.IsValid.Should().BeTrue(string.Join("; ", validation.Messages));
    }

    private static OperationRequest Request(string connectionKey) => new()
    {
        OperationId = ServicePublishOperation.OperationId,
        ConnectionId = connectionKey,
        ServiceName = "parcels",
        Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["schema"] = "public",
            ["table"] = "parcels",
            ["layerName"] = "Parcels",
        },
    };

    private static OperationPolicyContext Context() => new() { PrincipalId = "agent-1" };
}
