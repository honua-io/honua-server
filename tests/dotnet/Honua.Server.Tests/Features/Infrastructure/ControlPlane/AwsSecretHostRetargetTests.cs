// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using FluentAssertions;
using Honua.Cloud.Aws.Features.ControlPlane;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class AwsSecretHostRetargetTests
{
    private const string SecretId = "honua-cert-db";
    private const string Password = "not-for-logs";

    private readonly IAmazonSecretsManager _provider = Substitute.For<IAmazonSecretsManager>();
    private string _stored = ConnectionTo("original.internal");

    public AwsSecretHostRetargetTests()
    {
        _provider.GetSecretValueAsync(Arg.Any<GetSecretValueRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new GetSecretValueResponse { SecretString = _stored });
        _provider.PutSecretValueAsync(Arg.Any<PutSecretValueRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _stored = call.Arg<PutSecretValueRequest>().SecretString;
                return new PutSecretValueResponse();
            });
    }

    [UnitTest]
    public async Task PointAtAsync_ProviderAccepts_ChangesOnlyTheHost()
    {
        using var retarget = CreateRetarget();

        (await retarget.PointAtAsync(SecretId, "restored.internal", CancellationToken.None)).Should().BeTrue();

        (await retarget.ReadHostAsync(SecretId, CancellationToken.None)).Should().Be("restored.internal");
        _stored.Should().Contain(Password);
    }

    [UnitTest]
    public async Task ReadHostAsync_ProviderIsUnavailable_ReportsAnOutageInsteadOfAMissingHost()
    {
        _provider.GetSecretValueAsync(Arg.Any<GetSecretValueRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(Unavailable());
        using var retarget = CreateRetarget();

        var act = () => retarget.ReadHostAsync(SecretId, CancellationToken.None);

        await act.Should().ThrowAsync<DeployProviderTransientException>();
    }

    [UnitTest]
    public async Task ReadHostAsync_ProviderRefuses_ReturnsNoHost()
    {
        _provider.GetSecretValueAsync(Arg.Any<GetSecretValueRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(Refused());
        using var retarget = CreateRetarget();

        (await retarget.ReadHostAsync(SecretId, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task PointAtAsync_ProviderRefusesTheWrite_ReturnsFalse()
    {
        _provider.PutSecretValueAsync(Arg.Any<PutSecretValueRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(Refused());
        using var retarget = CreateRetarget();

        (await retarget.PointAtAsync(SecretId, "restored.internal", CancellationToken.None)).Should().BeFalse();
    }

    [UnitTest]
    public async Task PointAtAsync_ChangeIsNotVisibleYet_ReportsATimeoutWithoutTheSecret()
    {
        _provider.PutSecretValueAsync(Arg.Any<PutSecretValueRequest>(), Arg.Any<CancellationToken>()).Returns(new PutSecretValueResponse());
        using var retarget = CreateRetarget();

        var act = () => retarget.PointAtAsync(SecretId, "restored.internal", CancellationToken.None);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.ToString().Should().NotContain(Password);
    }

    private AwsSecretHostRetarget CreateRetarget()
        => new(Options.Create(new RestoreCellOptions { ConnectionSecretId = SecretId }), new AwsSecretStringClient(_provider));

    private static string ConnectionTo(string host) => $"Host={host};Database=honua;Username=honua;Password={Password}";

    private static AmazonSecretsManagerException Unavailable()
        => new("service unavailable") { StatusCode = HttpStatusCode.ServiceUnavailable };

    private static AmazonSecretsManagerException Refused()
        => new("access denied") { StatusCode = HttpStatusCode.BadRequest, ErrorCode = "AccessDeniedException" };
}
