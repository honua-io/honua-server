// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Geoprocessing;

namespace Honua.Ai.Protocols.Mcp.Tools;

// An operation an approved tool call performs, with the operator scope it needs. Before the tool runs,
// each one is held to what the proposing agent may do.
internal sealed record ReplayedOperation(string OperationId, OperatorOperation Scope)
{
    public static readonly ReplayedOperation DatasetImport = new(StagedImportOperation.ImportOperationId, OperatorOperation.Create);

    public static readonly ReplayedOperation ServicePublish = new(PublishServiceTool.PublishOperationId, OperatorOperation.Publish);

    public static readonly ReplayedOperation JobControl = new("control-plane.geoprocess", OperatorOperation.ExecuteMutatingProcess);
}
