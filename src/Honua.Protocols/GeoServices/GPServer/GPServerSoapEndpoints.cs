// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Xml.Linq;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.GeoServices.GPServer.Models;
using Honua.ServiceDefaults;
using static Honua.Protocols.GeoServices.Soap.GeoServicesSoapProtocol;

namespace Honua.Protocols.GeoServices.GPServer;

// SOAP execution uses the same authorized catalog and canonical job runtime as GPServer REST, so this adapter does not become a second process engine.
internal static class GPServerSoapEndpoints
{
    internal static void MapGPServerSoapEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/services/{serviceId}/GPServer", HandleRequestAsync)
            .WithName("GeoServicesSoapGPServer")
            .WithDisplayName("ArcGIS SOAP GPServer")
            .WithSummary("Discover and execute GPServer tasks through ArcGIS SOAP")
            .WithTags("GPServer")
            .Produces(StatusCodes.Status200OK, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status400BadRequest, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status401Unauthorized, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status403Forbidden, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status404NotFound, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status415UnsupportedMediaType, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status500InternalServerError, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status501NotImplemented, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status503ServiceUnavailable, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            // Service access is enforced by the same helper used by REST metadata.
            .AllowAnonymous()
            .WithMetadata(ApiKeyRefusal);
    }

    private static async Task<IResult> HandleRequestAsync(string serviceId, HttpContext context)
    {
        var request = await TryReadSoapRequestAsync(context).ConfigureAwait(false);
        if (request.ErrorResult is not null)
        {
            return request.ErrorResult;
        }

        var operation = request.Operation!;
        var soap = request.SoapNamespace!;
        var name = operation.Name.LocalName;
        var ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GPServerSoapEndpoints));
        using var scope = HonuaTelemetryScope.StartFeature($"soap-{name}", "GPServer", "*", context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId)
            .WithTag(HonuaTelemetry.Tags.Operation, name);
        try
        {
            var routingResponse = await GPServerEndpoints.TryHandleRoutingSoapAsync(context, operation, soap, ct).ConfigureAwait(false);
            if (routingResponse is not null)
            {
                return Complete(scope, routingResponse);
            }

            var validation = await GPServerEndpoints.ValidateServiceAsync(context, serviceId, logger, ct).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                return Complete(scope, CreateSoapFaultFromResult(validation.ErrorResult!, "GP service was not found or is not accessible.", soap));
            }

            if (GPServerSoapExecution.IsExecutionOperation(name))
            {
                return Complete(scope, await GPServerEndpoints.HandleSoapExecutionAsync(context, operation, soap, ct).ConfigureAwait(false));
            }

            var catalog = context.RequestServices.GetRequiredService<IProcessCatalog>();
            XElement result;
            switch (name)
            {
                case "GetToolInfos":
                case "GetTaskInfos":
                    if (operation.HasElements || !string.IsNullOrWhiteSpace(operation.Value))
                    {
                        return Complete(scope, CreateSoapFault("This operation does not accept arguments.", StatusCodes.Status400BadRequest, soap));
                    }
                    result = new XElement("Result", GPServerEndpoints.BuildPublishedTaskNames(catalog)
                        .Select(task => (Task: task, Definition: GPServerEndpoints.ResolveTaskDefinition(catalog, task)))
                        .Where(entry => entry.Definition is not null)
                        .Select(entry => BuildToolInfo(GPServerEndpoints.BuildTaskInfo(entry.Task, entry.Definition!))));
                    break;
                case "GetToolNames":
                case "GetTaskNames":
                    if (operation.HasElements || !string.IsNullOrWhiteSpace(operation.Value))
                    {
                        return Complete(scope, CreateSoapFault("This operation does not accept arguments.", StatusCodes.Status400BadRequest, soap));
                    }
                    result = new XElement("Result", GPServerEndpoints.BuildPublishedTaskNames(catalog).Select(task => new XElement("String", task)));
                    break;
                case "GetToolInfo":
                    var arguments = operation.Elements().ToArray();
                    if (arguments.FirstOrDefault(argument => argument.Name != XName.Get("ToolName")) is { } unsupported)
                    {
                        return Complete(scope, CreateSoapFault($"GetToolInfo does not accept the '{unsupported.Name.LocalName}' argument; its only argument is ToolName.", StatusCodes.Status400BadRequest, soap));
                    }
                    if (arguments.Length != 1 || arguments[0].HasElements)
                    {
                        return Complete(scope, CreateSoapFault("GetToolInfo requires one ToolName argument.", StatusCodes.Status400BadRequest, soap));
                    }
                    var taskName = arguments[0].Value;
                    var canonicalName = GPServerEndpoints.BuildPublishedTaskNames(catalog)
                        .FirstOrDefault(candidate => string.Equals(candidate, taskName, StringComparison.Ordinal));
                    var definition = canonicalName is null ? null : GPServerEndpoints.ResolveTaskDefinition(catalog, canonicalName);
                    if (definition is null || !GPServerExecutionPolicy.IsJobCallable(definition))
                    {
                        return Complete(scope, CreateSoapFault("The requested task was not found.", StatusCodes.Status404NotFound, soap));
                    }
                    result = BuildToolInfo(GPServerEndpoints.BuildTaskInfo(canonicalName!, definition));
                    result.Name = "Result";
                    break;
                case "GetExecutionType":
                case "GetResultMapServerName":
                    if (operation.HasElements || !string.IsNullOrWhiteSpace(operation.Value))
                    {
                        return Complete(scope, CreateSoapFault("This operation does not accept arguments.", StatusCodes.Status400BadRequest, soap));
                    }
                    result = new XElement("Result", name == "GetExecutionType" ? "esriExecutionTypeAsynchronous" : string.Empty);
                    break;
                default:
                    return Complete(scope, CreateSoapFault("The requested GPServer SOAP operation is not implemented.", StatusCodes.Status501NotImplemented, soap));
            }

            return Complete(scope, CreateSoapResponse(soap, operation.Name.NamespaceUri(), name + "Response", result));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            scope.RecordException(exception);
            GPServerLog.SoapOperationFailed(logger, serviceId, name, exception);
            return Complete(scope, CreateSoapFault("The GPServer operation could not be completed.",
                exception is OperationCanceledException ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError, soap));
        }
    }

    internal static XElement BuildToolInfo(GPTaskInfoResponse task)
        => new("GPToolInfo",
            new XElement("Name", task.Name),
            new XElement("DisplayName", task.DisplayName),
            new XElement("Category", task.Category),
            new XElement("Help", task.Description),
            new XElement("ParameterInfo", (task.Parameters ?? []).Select(parameter => new XElement("GPParameterInfo",
                new XElement("Name", parameter.Name),
                new XElement("DisplayName", parameter.DisplayName),
                new XElement("Category", string.Empty),
                new XElement("DataType", GetSoapDataType(parameter.DataType)),
                new XElement("Direction", parameter.Direction),
                new XElement("ParamType", parameter.ParameterType),
                parameter.ChoiceList is null ? null : new XElement("ChoiceList", parameter.ChoiceList.Select(value => new XElement("String", value))),
                BuildParameterValue(parameter)))));

    private static string GetSoapDataType(string? dataType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataType);
        return dataType.StartsWith("GPMultiValue:", StringComparison.Ordinal) ? "GPMultiValue" : dataType;
    }

    private static XElement BuildParameterValue(GPParameterInfo parameter)
    {
        // Desktop SOAP clients instantiate the parameter from this concrete GPValue object.
        // Omitting it for an unset default leaves the native parameter untyped.
        // Empty typed objects describe unset values; they do not add defaults
        // to the shared process catalog or to REST metadata.
        var value = new XElement("Value",
            new XAttribute(XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance"),
                "tns:" + GetSoapDataType(parameter.DataType)));
        if (parameter.DataType is { } dataType && dataType.StartsWith("GPMultiValue:", StringComparison.Ordinal))
        {
            value.Add(new XElement("MemberDataType", dataType["GPMultiValue:".Length..]));
        }

        if (parameter.DefaultValue is not { } defaultValue || defaultValue.ValueKind == JsonValueKind.Null)
        {
            return value;
        }

        // Only scalar defaults have an established SOAP value mapping.
        if (parameter.DataType is "GPString" or "GPLong" or "GPDouble" or "GPBoolean" or "GPDate")
        {
            value.Add(new XElement("Value", defaultValue.ValueKind == JsonValueKind.String
                ? defaultValue.GetString()
                : defaultValue.GetRawText()));
        }

        return value;
    }

    private static IResult Complete(HonuaTelemetryScope scope, IResult result)
    {
        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
        scope.WithTag("http.response.status_code", status);
        if (status < 400)
        {
            scope.SetSuccess(1);
        }
        else
        {
            scope.SetError();
        }
        return result;
    }
}
