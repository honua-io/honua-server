// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

internal static partial class Wfs20DispatcherEndpoint
{
    private const string StoredQueryParameterValuesItemKey = "__honua_wfs20_stored_query_parameter_values";

    private static IResult? ValidateDropStoredQueryXmlRoot(HttpContext context)
    {
        if (context.Items.TryGetValue(ParsedXmlDocumentItemKey, out var rawDocument) &&
            rawDocument is XDocument parsedDocument &&
            !string.Equals(
                parsedDocument.Root?.Name.LocalName,
                Wfs20Utilities.Operations.DropStoredQuery,
                StringComparison.OrdinalIgnoreCase))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                "DropStoredQuery XML request must have a DropStoredQuery root element.",
                "request");
        }

        return null;
    }

    private static void StoreParsedXmlParameters(
        HttpContext context,
        Dictionary<string, string> dispatchValues,
        Dictionary<string, string>? storedQueryParameters)
    {
        context.Items[RequestParameterValuesItemKey] = BuildStoredQueryLookupValues(dispatchValues, storedQueryParameters);
        if (storedQueryParameters is not null)
        {
            context.Items[StoredQueryParameterValuesItemKey] = storedQueryParameters;
        }
    }

    private static string? GetStoredQueryParameter(
        HttpContext context,
        WfsRequestParameters parameters,
        params string[] names)
    {
        if (context.Items.TryGetValue(StoredQueryParameterValuesItemKey, out var rawStored) &&
            rawStored is IReadOnlyDictionary<string, string> storedParameters)
        {
            foreach (var name in names)
            {
                if (storedParameters.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return parameters.Get(names);
    }

    private static Dictionary<string, string> BuildStoredQueryLookupValues(
        Dictionary<string, string> dispatchValues,
        Dictionary<string, string>? storedQueryParameters)
    {
        if (storedQueryParameters is null)
        {
            return dispatchValues;
        }

        var merged = new Dictionary<string, string>(dispatchValues, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in storedQueryParameters)
        {
            merged[pair.Key] = pair.Value;
        }

        return merged;
    }
}
