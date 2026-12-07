// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Abstractions;

/// <summary>
/// Computes a lightweight snapshot token for a source-backed feature relation so multi-artifact
/// exports can verify that the source did not change between capture and tile generation.
/// </summary>
public interface IFeatureSourceSnapshotFence
{
    /// <summary>
    /// Captures a deterministic snapshot token representing the current rows of the source relation.
    /// </summary>
    Task<string> CaptureSnapshotTokenAsync(CancellationToken cancellationToken = default);
}
