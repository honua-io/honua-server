// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Infrastructure.StagedUploads;

internal static class StagedContentStoreExtensions
{
    // Deletes a losing or rejected write.
    public static async Task DiscardAsync(this IStagedContentStore content, Guid sessionId, string storageKey)
    {
        try
        {
            await content.DeleteAsync(sessionId, storageKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StagedUploadException)
        {
            // The store has logged the failure, and the session's cleanup removes the file later.
        }
    }
}
