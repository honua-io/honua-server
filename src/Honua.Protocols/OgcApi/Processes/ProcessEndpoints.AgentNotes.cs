// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Geoprocessing;
using Honua.Protocols.Ogc.Api.Processes.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Processes;

internal static partial class ProcessEndpoints
{
    private static void MapOgcProcessesAgentNoteEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet($"{BasePath}/processes/{{processId}}/agents", GetProcessAgentNote)
            .WithTags(Tag)
            .WithName("OgcProcessAgentNote")
            .WithSummary("Get catalog-derived agent note for a process")
            .Produces<AgentNoteDocument>(StatusCodes.Status200OK, MediaTypes.Json)
            .Produces<OgcProcessError>(StatusCodes.Status404NotFound)
            .ExcludeFromDescription()
            .AllowAnonymous();
    }

    private static IResult GetProcessAgentNote(
        string processId,
        IOgcProcessesCatalog processCatalog)
    {
        EnrichActivity("GetProcessAgentNote");

        var definition = processCatalog.GetProcess(processId);
        if (definition is null || !IsPublishedOgcProcess(definition))
        {
            return OgcProcessesResults.NoSuchProcess(processId);
        }

        var note = OperationAgentNoteGenerator.Generate(definition, BuiltInProcessCatalog.CatalogVersion);
        return Results.Json(note, AgentNoteJsonContext.Default.AgentNoteDocument, MediaTypes.Json);
    }
}
