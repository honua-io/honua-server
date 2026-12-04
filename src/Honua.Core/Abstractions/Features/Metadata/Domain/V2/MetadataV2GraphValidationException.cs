// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

public sealed class MetadataV2GraphValidationException : Exception
{
    public MetadataV2GraphValidationException(IReadOnlyList<string> errors)
        : base($"Metadata v2 graph failed validation: {string.Join("; ", errors)}")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}
