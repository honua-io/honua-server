// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Domain;

namespace Honua.Core.Features.Console.Abstractions;

// The write named a generation other than the stored one, so applying it would overwrite a newer edit.
public sealed class ConsoleContentStaleGenerationException()
    : InvalidOperationException("Stale generation; refresh and retry.")
{
    public static void ThrowIfStale(ConsoleContentItem stored, long expectedGeneration)
    {
        if ((stored.Generation ?? 0) != expectedGeneration)
            throw new ConsoleContentStaleGenerationException();
    }
}
