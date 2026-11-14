// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Collection("Database")]
public sealed class PostgresReleaseImageHistoryTests : IAsyncLifetime
{
    private readonly PostgresFixture _postgres = new();
    private static readonly string FirstImage = "registry.example/honua/server@sha256:" + new string('a', 64);
    private static readonly string SecondImage = "registry.example/honua/server@sha256:" + new string('b', 64);

    public async Task InitializeAsync()
    {
        await _postgres.InitializeAsync();
        await using var command = _postgres.DataSource.CreateCommand("CREATE SCHEMA IF NOT EXISTS honua");
        await command.ExecuteNonQueryAsync();
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }
        command.CommandText = await File.ReadAllTextAsync(Path.Join(directory!.FullName,
            "src", "Honua.Server", "Migrations", "164_CreateReleaseImageHistory.sql"));
        await command.ExecuteNonQueryAsync();
        command.CommandText = "TRUNCATE honua.release_image_history";
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => _postgres.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task StartAsync_ImmutableImageWithoutCdn_RecordsRunningImage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Deployment:ImageUri"] = FirstImage,
        }).Build();
        await using var services = new ServiceCollection().AddSingleton(_postgres.DataSource).BuildServiceProvider();
        using var recorder = new ReleaseImageHistoryRecorder(services, configuration,
            NullLogger<ReleaseImageHistoryRecorder>.Instance);
        var beforeStartup = DateTimeOffset.UtcNow;

        await recorder.StartAsync(CancellationToken.None);
        await recorder.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(15));

        var observed = await new PostgresReleaseImageHistory(_postgres.DataSource).ReadAsync();
        observed.Should().ContainSingle().Which.ImageUri.Should().Be(FirstImage);
        observed[0].FirstSeenAt.Should().BeOnOrAfter(beforeStartup);
        observed[0].ReleaseVersion.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task RecordAsync_RollingTasksAndRollback_PreserveDistinctImmutableHistory()
    {
        var history = new PostgresReleaseImageHistory(_postgres.DataSource);
        var firstSeen = DateTimeOffset.Parse("2026-11-14T03:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var first = new ReleaseImageObservation(FirstImage, "2026.1-rc.1", firstSeen);
        await history.RecordAsync(first);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => history.RecordAsync(first with
        {
            FirstSeenAt = firstSeen.AddMinutes(1),
        })));
        var second = new ReleaseImageObservation(SecondImage, "2026.1-rc.2", firstSeen.AddMinutes(5));
        await history.RecordAsync(second);
        await history.RecordAsync(first with { FirstSeenAt = firstSeen.AddMinutes(10) });

        var observed = await history.ReadAsync();

        observed.Should().Equal(second, first);
    }

    [IntegrationTheory]
    [InlineData("registry.example/honua/server:latest")]
    [InlineData("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("deadbeef")]
    [Operation(Operations.TestInfrastructure)]
    public async Task RecordAsync_MutableOrIncompleteReference_IsRefused(string imageUri)
    {
        var history = new PostgresReleaseImageHistory(_postgres.DataSource);
        var record = () => history.RecordAsync(new ReleaseImageObservation(imageUri, "version", DateTimeOffset.UtcNow));

        await record.Should().ThrowAsync<ArgumentException>();
        (await history.ReadAsync()).Should().BeEmpty();
    }
}
