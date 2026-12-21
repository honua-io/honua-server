// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportJobExecutorTests
{
    private const string GeoServerOrigin = "https://8.8.8.8";
    private const string HonuaOrigin = "https://honua.example.com";

    [UnitTest]
    public async Task GeoServerJobExecutor_WithEachSecretBoundToItsOwnDestination_Imports()
    {
        var importer = await RunWithBoundSecretsAsync(passwordOrigin: GeoServerOrigin, apiKeyOrigin: HonuaOrigin);

        await importer.Received(1).ImportConfigurationAsync(
            Arg.Is<GeoServerImportRequest>(resolved =>
                resolved.Password == "GEOSERVER_PASSWORD-value" && resolved.HonuaApiKey == "HONUA_TARGET_KEY-value"),
            Arg.Any<IProgress<GeoServerImportProgress>?>(),
            Arg.Any<CancellationToken>());
        importer.ReceivedCalls().Should().HaveCount(1);
    }

    [UnitTheory]
    [InlineData(HonuaOrigin, HonuaOrigin)]
    [InlineData(GeoServerOrigin, GeoServerOrigin)]
    public async Task GeoServerJobExecutor_WithASecretBoundToTheOtherDestination_ImportsNothing(
        string passwordOrigin, string apiKeyOrigin)
    {
        var importer = await RunWithBoundSecretsAsync(passwordOrigin, apiKeyOrigin);

        importer.ReceivedCalls().Should().BeEmpty();
    }

    private static async Task<IGeoServerImportService> RunWithBoundSecretsAsync(string passwordOrigin, string apiKeyOrigin)
    {
        var importer = Substitute.For<IGeoServerImportService>();
        using var provider = CreateGeoServerProvider(importer, BoundSecrets(passwordOrigin, apiKeyOrigin));
        var (jobs, jobManager, executor) = CreateGeoServerExecutor(provider);
        var request = GeoServerRequest("geoserver-secret-destination") with
        {
            Username = "reader",
            PasswordSecretReference = "env:GEOSERVER_PASSWORD",
            HonuaApiKeySecretReference = "env:HONUA_TARGET_KEY"
        };
        await jobManager.SubmitAsync(
            request,
            GeoServerImportProgress.CreateInitial(request.JobId!, request.GeoServerRestUrl, request.TargetHonuaUrl),
            CancellationToken.None);

        await executor.ExecuteAsync(
            (await jobs.GetAsync(request.JobId!))!, Substitute.For<IJobExecutionContext>(), CancellationToken.None);
        return importer;
    }

    private static RequestSecretReferenceResolver BoundSecrets(string passwordOrigin, string apiKeyOrigin)
    {
        var provider = Substitute.For<IConnectionSecretResolver>();
        provider.GetSupportedProviders().Returns(["env"]);
        provider.ResolveSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<string>()["env:".Length..] + "-value");
        return new RequestSecretReferenceResolver(
            provider,
            new RequestSecretReferenceOptions
            {
                AllowedEnvironmentVariables = ["GEOSERVER_PASSWORD", "HONUA_TARGET_KEY"],
                DestinationBindings =
                [
                    new() { ReferencePrefix = "env:GEOSERVER_PASSWORD", Destinations = [passwordOrigin] },
                    new() { ReferencePrefix = "env:HONUA_TARGET_KEY", Destinations = [apiKeyOrigin] }
                ]
            },
            NullLogger<RequestSecretReferenceResolver>.Instance);
    }
}
