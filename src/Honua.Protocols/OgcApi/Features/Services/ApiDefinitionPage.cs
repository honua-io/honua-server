// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;

namespace Honua.Protocols.Ogc.Api.Features.Services;

internal static class ApiDefinitionPage
{
    private static readonly string[] _methods = ["get", "post", "put", "patch", "delete"];

    public static string Build(string openApiJson)
    {
        using var document = JsonDocument.Parse(openApiJson);
        var root = document.RootElement;
        var title = Text(root.GetProperty("info"), "title");
        var html = new StringBuilder()
            .Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\" />\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />\n<title>").Append(title)
            .Append("</title>\n<style>body{font-family:sans-serif;margin:2rem;max-width:70rem}dt{margin-top:1rem}</style>\n</head>\n<body>\n<h1>")
            .Append(title).Append("</h1>\n<p>").Append(Text(root.GetProperty("info"), "description"))
            .Append("</p>\n<p><a href=\"../../openapi.json\">OpenAPI document</a></p>\n<dl>\n");
        foreach (var path in root.GetProperty("paths").EnumerateObject())
        {
            foreach (var operation in path.Value.EnumerateObject().Where(member => _methods.Contains(member.Name)))
            {
                AppendOperation(html, $"{operation.Name.ToUpperInvariant()} /ogc/features{path.Name}", operation.Value);
            }
        }

        return html.Append("</dl>\n</body>\n</html>").ToString();
    }

    private static void AppendOperation(StringBuilder html, string address, JsonElement operation)
        => html.Append("<dt><code>").Append(WebUtility.HtmlEncode(address)).Append("</code></dt>\n<dd><strong>")
            .Append(Text(operation, "summary")).Append("</strong> ")
            .Append(Text(operation, "description")).Append("</dd>\n");

    private static string Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) ? WebUtility.HtmlEncode(value.ToString()) : string.Empty;
}
