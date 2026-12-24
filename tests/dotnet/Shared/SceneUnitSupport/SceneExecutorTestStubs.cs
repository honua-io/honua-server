// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

internal sealed class StubFeatureSource : ISceneFeatureSource
{
    public IReadOnlyList<SceneFeature> Features { get; set; } = Array.Empty<SceneFeature>();
    public Exception? StreamFailure { get; set; }
    public int StreamInvocationCount { get; private set; }
    public SceneSourceLayer? LastLayer { get; private set; }

    public async IAsyncEnumerable<SceneFeature> StreamAsync(
        SceneSourceLayer layer,
        IReadOnlyList<string> includeAttributes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StreamInvocationCount++;
        LastLayer = layer;
        if (StreamFailure is not null)
        {
            throw StreamFailure;
        }
        foreach (var feature in Features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return includeAttributes.Count == 0 ? feature : feature with
            {
                Attributes = feature.Attributes
                    .Where(attribute => includeAttributes.Contains(attribute.Key, StringComparer.OrdinalIgnoreCase))
                    .ToDictionary(StringComparer.Ordinal)
            };
            await Task.Yield();
        }
    }
}

internal sealed class StubRegistrationService : ISceneRegistrationService
{
    public List<SceneDatasetRecord> Records { get; } = new();
    public List<Guid> DeactivatedDatasetIds { get; } = new();
    public bool RejectNextRegistration { get; set; }

    public Task<SceneDatasetRecord> RegisterAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default)
    {
        if (RejectNextRegistration)
        {
            throw new SceneDatasetAlreadyExistsException("duplicate");
        }
        Records.Add(record);
        return Task.FromResult(record);
    }

    public Task<SceneDatasetRecord?> GetAsync(Guid datasetId, CancellationToken cancellationToken = default)
        => Task.FromResult(Records.Find(r => r.DatasetId == datasetId));

    public Task<SceneDatasetRecord?> GetBySceneIdAsync(string id, CancellationToken cancellationToken = default)
        => Task.FromResult(Records.Find(r => r.Id == id));

    public Task<IReadOnlyList<SceneDatasetRecord>> ListAsync(bool includeInactive = false, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SceneDatasetRecord>>(Records);

    public Task<SceneDatasetRecord> UpdateAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default)
        => Task.FromResult(record);

    public Task<bool> DeactivateAsync(Guid datasetId, CancellationToken cancellationToken = default)
    {
        DeactivatedDatasetIds.Add(datasetId);
        var idx = Records.FindIndex(r => r.DatasetId == datasetId);
        if (idx < 0)
        {
            return Task.FromResult(false);
        }
        Records[idx] = Records[idx] with { Status = SceneDatasetStatus.Inactive };
        return Task.FromResult(true);
    }
}

internal sealed class EmptyServices : IServiceProvider
{
    public static EmptyServices Instance { get; } = new();

    public object? GetService(Type serviceType) => null;
}

internal sealed class TestHostEnvironment : IHostEnvironment
{
    public string ApplicationName { get; set; } = "Honua.Tests";
    public string EnvironmentName { get; set; } = "Test";
    public string ContentRootPath { get; set; } = Path.GetTempPath();
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
