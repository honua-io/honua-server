// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin;

internal sealed class FolderTargetNotFoundException : KeyNotFoundException
{
    private FolderTargetNotFoundException(string message) : base(message)
    {
    }

    internal static FolderTargetNotFoundException Folder(string id) => new($"Folder '{id}' was not found.");

    internal static FolderTargetNotFoundException Service(string name) => new($"Service '{name}' was not found.");
}
