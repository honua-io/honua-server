// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Server.Features.Admin.LayerUsage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerUsageRegistrationTests
{
    private const string EnabledKey = "Observability:LayerUsage:Enabled";

    [UnitTest]
    public async Task AddHonuaLayerUsage_ServingHost_RunsTheRecorderTheExporterAndRetention()
    {
        await using var services = BuildServices(new Dictionary<string, string?> { [EnabledKey] = "true" });

        services.GetServices<IHostedService>().Select(static service => service.GetType()).Should().Equal(
            typeof(LayerUsageAuditSinkExporter), typeof(LayerUsageRecorder), typeof(LayerUsageRetentionService));
        services.GetRequiredService<IOptions<LayerUsageOptions>>().Value.Enabled.Should().BeTrue();
    }

    [UnitTest]
    public async Task AddHonuaLayerUsage_EventHandlerHost_SamplesNothingBecauseNothingWouldWriteIt()
    {
        await using var services = BuildServices(new Dictionary<string, string?>
        {
            [EnabledKey] = "true",
            [ControlPlaneEventHandlerHost.HandlerEnvironmentVariable] = "events",
        });

        services.GetServices<IHostedService>().Should().BeEmpty();
        services.GetRequiredService<IOptions<LayerUsageOptions>>().Value.Enabled.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("many")]
    public void AddHonuaLayerUsage_NoRoomForRows_IsRefusedRatherThanDeletingTheHistory(string maxStoredRows)
    {
        var register = () => BuildServices(new Dictionary<string, string?> { ["Observability:LayerUsage:MaxStoredRows"] = maxStoredRows });

        register.Should().Throw<InvalidOperationException>().WithMessage("*MaxStoredRows*");
    }

    private static ServiceProvider BuildServices(Dictionary<string, string?> settings)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton(new AuditExportDispatcher(
                new AuditExportDispatcherOptions(),
                new InMemoryAuditDeadLetterStore(),
                NullLogger<AuditExportDispatcher>.Instance))
            .AddHonuaLayerUsage(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
            .BuildServiceProvider();
}
