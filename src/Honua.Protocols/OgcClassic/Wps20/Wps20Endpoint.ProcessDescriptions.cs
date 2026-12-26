// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Protocols.Ogc.Classic.Wps20;

internal static partial class Wps20Endpoint
{
    private sealed class ProcessDescriptionRequest
    {
        public required IProcessCatalog Catalog { get; init; }
        public required Wps20ConformanceEcho Echo { get; init; }
        public required List<string> Identifiers { get; init; }
    }

    private static IResult? AppendProcessDescriptions(
        ProcessDescriptionRequest request,
        StringBuilder descriptions)
    {
        if (request.Identifiers.Contains("ALL", StringComparer.OrdinalIgnoreCase))
        {
            foreach (var process in request.Catalog.ListProcesses()
                         .Where(ProcessExecutionEligibility.IsJobCallable)
                         .OrderBy(process => process.ProcessId, StringComparer.Ordinal))
            {
                descriptions.Append(DescribeCanonicalProcess(process));
            }
            if (request.Echo.Enabled)
            {
                descriptions.Append(DescribeEchoProcess(request.Echo.ProcessId));
            }
            return null;
        }
        foreach (var token in request.Identifiers)
        {
            if (request.Echo.IsEchoProcess(token))
            {
                descriptions.Append(DescribeEchoProcess(token));
            }
            else if (request.Catalog.GetProcess(token) is { } process
                     && ProcessExecutionEligibility.IsJobCallable(process))
            {
                descriptions.Append(DescribeCanonicalProcess(process));
            }
            else
            {
                return Exception("NoSuchProcess", $"Process '{token}' does not exist.", "identifier", StatusCodes.Status404NotFound);
            }
        }
        return null;
    }

    private static List<string>? DeduplicateProcessIdentifiers(string[] tokens, int maxIdentifiers)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<string>();
        foreach (var token in tokens)
        {
            if (string.Equals(token, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                return ["ALL"];
            }

            if (!seen.Add(token))
            {
                continue;
            }

            if (unique.Count >= maxIdentifiers)
            {
                return null;
            }

            unique.Add(token);
        }

        return unique;
    }
}
