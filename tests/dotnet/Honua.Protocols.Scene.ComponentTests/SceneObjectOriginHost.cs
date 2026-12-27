// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.Server.Tests.Features.Protocols.Scene;
using Honua.TestKit.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Scene.ComponentTests;

// A replica with an empty scene directory in front of a shared object store.
internal sealed class SceneObjectOriginHost : IAsyncDisposable, ISceneDatasetRegistry, ISceneAssetHydrator
{
    internal const string AdminKey = "Component-Scene-Only-8!Yq";
    internal const string SigningKey = "component-scene-signing-key-aBcD1234ZxYw";

    private static readonly string FixtureRoot = SceneFixtureRoots.Resolve("i3s-production");

    private readonly ActivityListener _activities;
    private ComponentTestHost _host = null!;

    private SceneObjectOriginHost()
    {
        _activities = new ActivityListener
        {
            ShouldListenTo = static source => source.Name.StartsWith("Honua", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => Telemetry.Enqueue(
                string.Join(' ', activity.TagObjects.Select(tag => $"{activity.DisplayName} {tag.Key}={tag.Value}")))
        };
        ActivitySource.AddActivityListener(_activities);
    }

    public HttpClient Client => _host.Client;

    public PinnedSceneObjectStore Store { get; } = new();

    public MovableClock Clock { get; } = new();

    public ConcurrentQueue<string> Telemetry { get; } = new();

    public ConcurrentQueue<string> HydratedScenes { get; } = new();

    public string AssetRoot { get; } = Path.Join(Path.GetTempPath(), $"honua-origin-host-{Guid.NewGuid():N}");

    public string CityPrefix { get; set; } = "scenes/city/rev-1";

    public static async Task<SceneObjectOriginHost> StartAsync()
    {
        var origin = new SceneObjectOriginHost();
        origin._host = await SceneComponentTests.StartAsync(new SceneHostOptions { Configure = origin.Configure });
        return origin;
    }

    public void Put(string relativePath, string text) => Put(relativePath, Encoding.UTF8.GetBytes(text));

    public void Put(string relativePath, byte[] bytes) => Store.Put($"{CityPrefix}/{relativePath}", bytes);

    public ValueTask<SceneDataset?> FindAsync(string id, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(id switch
        {
            "city" => Scene(id, CityPrefix),
            "vault" or "annex" => Scene(id, $"scenes/{id}") with { AccessPolicy = new AccessPolicy { AllowAnonymous = false } },
            "cloud" => CopcScene(id),
            "vault-cloud" => CopcScene(id) with { AccessPolicy = new AccessPolicy { AllowAnonymous = false } },
            _ => null
        });

    public Task EnsureLocalAsync(SceneDataset scene, CancellationToken cancellationToken = default)
    {
        HydratedScenes.Enqueue(scene.Id);
        foreach (var file in Directory.EnumerateFiles(FixtureRoot, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Join(scene.AssetRoot, Path.GetRelativePath(FixtureRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _activities.Dispose();
        if (Directory.Exists(AssetRoot))
        {
            Directory.Delete(AssetRoot, recursive: true);
        }
    }

    private SceneDataset Scene(string id, string prefix)
        => new() { Id = id, Name = id, DatasetId = Guid.NewGuid(), AssetRoot = Path.Join(AssetRoot, id), AssetStoragePrefix = prefix };

    private SceneDataset CopcScene(string id)
        => Scene(id, $"scenes/{id}") with { ServingFormat = SceneServingFormat.Copc, TilesetFileName = "cloud.copc.laz" };

    private void Configure(WebApplicationBuilder builder)
    {
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Public:BaseUrl"] = "https://gis.example.test",
            ["Honua:SceneAccessSigning:SigningKey"] = SigningKey,
            ["Scenes:ObjectOrigin:MaxRangeReadBytes"] = "64",
            ["Capabilities:Experimental:serve.3d-tiles-scene:Enabled"] = "true"
        });
        builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(new TelemetryLoggerProvider(Telemetry));
        builder.Services.AddSingleton<TimeProvider>(Clock);
        builder.Services.AddSingleton<ISceneDatasetRegistry>(this);
        builder.Services.AddSingleton<ISceneAssetHydrator>(this);
        builder.Services.AddSingleton<ICloudFileStorage>(Store);
        builder.Services.AddSingleton<ICloudRangeReader>(Store);
        builder.Services.Configure<CloudStorageOptions>(
            static options => options.AwsS3 = new AwsS3Options { BucketName = PinnedSceneObjectStore.Bucket });
    }

    internal sealed class MovableClock : TimeProvider
    {
        private TimeSpan _offset;

        public void Advance(TimeSpan by) => _offset += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;
    }

    private sealed class TelemetryLoggerProvider(ConcurrentQueue<string> telemetry) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new TelemetryLogger(categoryName, telemetry);

        public void Dispose()
        {
        }
    }

    // The framework's own request logs are filtered by configuration in production, so only product categories count.
    private sealed class TelemetryLogger(string category, ConcurrentQueue<string> telemetry) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => category.StartsWith("Honua", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                telemetry.Enqueue($"{category} {formatter(state, exception)} {exception}");
            }
        }
    }
}
