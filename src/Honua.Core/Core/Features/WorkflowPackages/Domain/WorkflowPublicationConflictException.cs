// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.WorkflowPackages.Domain;

public sealed class WorkflowPublicationConflictException : InvalidOperationException
{
    public WorkflowPublicationConflictException(string publicationId)
        : base($"Workflow publication '{publicationId}' already exists.")
    {
        PublicationId = publicationId;
    }

    public WorkflowPublicationConflictException(string publicationId, Exception? innerException)
        : base($"Workflow publication '{publicationId}' already exists.", innerException)
    {
        PublicationId = publicationId;
    }

    public string PublicationId { get; }
}
