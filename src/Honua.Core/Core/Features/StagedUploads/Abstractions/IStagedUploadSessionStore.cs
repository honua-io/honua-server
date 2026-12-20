// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Core.Features.StagedUploads.Abstractions;

public readonly record struct StagedUploadCompletion(string ContentKey, TimeSpan ArtifactRetention);

// The only authority for session state. File presence never makes a part or an artifact visible.
public interface IStagedUploadSessionStore
{
    Task<StagedUploadBeginning> BeginAsync(StagedUploadRequest request, StagedUploadTerms terms, CancellationToken cancellationToken = default);

    Task<StagedUploadSession> GetAsync(StagedUploadSessionKey key, CancellationToken cancellationToken = default);

    // Returns the part that won. A caller whose storage key differs from it deletes its own file.
    Task<StagedUploadPart> AcknowledgePartAsync(StagedUploadSessionKey key, StagedUploadPart part, CancellationToken cancellationToken = default);

    // Returns the completed session. A caller whose content key differs from it deletes its own file.
    Task<StagedUploadSession> CompleteAsync(StagedUploadSessionKey key, StagedUploadCompletion completion, CancellationToken cancellationToken = default);

    Task AbortAsync(StagedUploadSessionKey key, TimeSpan tombstoneRetention, CancellationToken cancellationToken = default);
}
