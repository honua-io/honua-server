// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Console.Abstractions;

// The write named a generation that is no longer the stored one, so applying it would overwrite a newer edit.
public sealed class ConsoleContentStaleGenerationException()
    : InvalidOperationException("Stale generation; refresh and retry.");
