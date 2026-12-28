// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;
using System.Xml.Schema;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.Soap;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.Catalog;

internal static partial class GeoservicesCatalogEndpoints
{
    private static async Task<IResult> HandlePostSoapCatalog(
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IRasterStore rasterStore,
        [FromServices] ILicenseStatusProvider licenseStatusProvider,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions,
        [FromServices] ILogger<GeoservicesCatalogLog> logger)
    {
        if (!IsSupportedSoapContentType(context.Request.ContentType))
        {
            var requestedSoap = RequestedSoapNamespace(context.Request);
            return GeoServicesSoapProtocol.CreateSoapFault(
                "Content-Type must be text/xml or application/soap+xml.",
                StatusCodes.Status415UnsupportedMediaType,
                requestedSoap);
        }

        XDocument request;
        try
        {
            using var reader = SoapRequestXml.CreateReader(context.Request.Body, MaxSoapRequestCharacters);
            request = await XmlDocumentLoader.LoadAsync(reader, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or XmlException or XmlSchemaValidationException)
        {
            return GeoServicesSoapProtocol.CreateSoapFault(
                SoapRequestXml.GetSafeErrorMessage(exception),
                StatusCodes.Status400BadRequest,
                RequestedSoapNamespace(context.Request));
        }

        XNamespace? envelopeNamespace = request.Root?.Name.NamespaceUri();
        if (request.Root?.Name.LocalName != "Envelope" ||
            (envelopeNamespace != Soap11EnvelopeNamespace && envelopeNamespace != Soap12EnvelopeNamespace))
        {
            return GeoServicesSoapProtocol.CreateSoapFault(
                "Unsupported SOAP envelope namespace.",
                StatusCodes.Status400BadRequest,
                RequestedSoapNamespace(context.Request));
        }

        var contentTypeSoap = RequestedSoapNamespace(context.Request);
        if (envelopeNamespace != contentTypeSoap)
        {
            return GeoServicesSoapProtocol.CreateSoapFault(
                "Content-Type does not match the SOAP envelope version.",
                StatusCodes.Status415UnsupportedMediaType,
                contentTypeSoap);
        }

        XNamespace soap = envelopeNamespace;
        var bodies = request.Root.Elements(soap + "Body").Take(2).ToArray();
        if (bodies.Length != 1)
        {
            return GeoServicesSoapProtocol.CreateSoapFault(
                "SOAP envelope must contain exactly one Body element.",
                StatusCodes.Status400BadRequest,
                soap);
        }

        var operations = bodies[0].Elements().Take(2).ToArray();
        if (operations is not { Length: 1 })
        {
            return GeoServicesSoapProtocol.CreateSoapFault(
                "SOAP body must contain exactly one catalog operation.",
                StatusCodes.Status400BadRequest,
                soap);
        }

        var operation = GeoServicesSoapProtocol.BindArgumentsByLocalName(operations[0]);

        XNamespace operationNamespace = operation.Name.NamespaceUri();
        if (!GeoServicesSoapNamespaces.IsSupported(operationNamespace.NamespaceName))
        {
            return GeoServicesSoapProtocol.CreateSoapFault(
                UnsupportedSoapNamespaceMessage,
                StatusCodes.Status400BadRequest,
                soap);
        }

        var operationName = operation.Name.LocalName;
        if (!IsSupportedSoapCatalogOperation(operationName))
        {
            return GeoServicesSoapProtocol.CreateSoapFault(
                $"Unsupported catalog operation '{operationName}'.",
                StatusCodes.Status400BadRequest,
                soap);
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            $"soap-catalog-{operationName}",
            HonuaTelemetry.Protocols.ImageServer,
            "*",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.Operation, operationName);

        try
        {
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            XElement payload;
            switch (operation.Name.LocalName)
            {
                case "GetServiceDescriptions":
                    payload = new XElement(
                        "ServiceDescriptions",
                        new XAttribute(xsi + "type", "tns:ArrayOfServiceDescription"),
                        await BuildSoapServiceDescriptionsAsync(
                            context,
                            graphProvider,
                            rasterStore,
                            licenseStatusProvider,
                            logger,
                            folderName: null).ConfigureAwait(false));
                    break;
                case "GetServiceDescriptionsEx":
                    var arguments = operation.Elements().ToArray();
                    var unsupportedArgument = arguments.FirstOrDefault(argument =>
                        !string.Equals(argument.Name.LocalName, "FolderName", StringComparison.OrdinalIgnoreCase));
                    if (unsupportedArgument is not null)
                    {
                        return CompleteSoapCatalogOperation(scope, GeoServicesSoapProtocol.CreateSoapFault(
                            $"GetServiceDescriptionsEx does not accept the '{unsupportedArgument.Name.LocalName}' argument; its only argument is FolderName.",
                            StatusCodes.Status400BadRequest,
                            soap));
                    }

                    if (arguments.Length > 1)
                    {
                        return CompleteSoapCatalogOperation(scope, GeoServicesSoapProtocol.CreateSoapFault(
                            "GetServiceDescriptionsEx accepts at most one FolderName argument.",
                            StatusCodes.Status400BadRequest,
                            soap));
                    }

                    var folderName = arguments.SingleOrDefault()?.Value.Trim();
                    payload = new XElement(
                        "ServiceDescriptions",
                        new XAttribute(xsi + "type", "tns:ArrayOfServiceDescription"),
                        await BuildSoapServiceDescriptionsAsync(
                            context,
                            graphProvider,
                            rasterStore,
                            licenseStatusProvider,
                            logger,
                            folderName).ConfigureAwait(false));
                    break;
                case "GetFolders":
                    var directory = await BuildServiceDirectoryProjectionAsync(context, graphProvider,
                        rasterStore, licenseStatusProvider, logger).ConfigureAwait(false);
                    ThrowIfSoapAccessDenied(directory);
                    payload = new XElement(
                        "FolderNames",
                        new XAttribute(xsi + "type", "tns:ArrayOfString"),
                        GeoServicesCatalogDirectory.FolderNames(directory.Entries).Select(name => new XElement("String", name)));
                    break;
                case "GetMessageVersion":
                    payload = new XElement("MessageVersion", SoapMessageVersion);
                    break;
                case "GetMessageFormats":
                    payload = new XElement("MessageFormats", SoapMessageFormat);
                    break;
                case "GetTokenServiceURL":
                    payload = new XElement(
                        "TokenServiceURL",
                        tokenOptions.Value.Enabled
                            ? $"{BaseUrlResolver.GetBaseUrl(context).TrimEnd('/')}/sharing/rest/generateToken"
                            : string.Empty);
                    break;
                case "RequiresTokens":
                    payload = new XElement(
                        "Result",
                        tokenOptions.Value.Enabled ? "1" : "0");
                    break;
                default:
                    return CompleteSoapCatalogOperation(scope, GeoServicesSoapProtocol.CreateSoapFault(
                        $"Unsupported catalog operation '{operation.Name.LocalName}'.",
                        StatusCodes.Status400BadRequest,
                        soap));
            }

            var response = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement(
                    soap + "Envelope",
                    new XAttribute(XNamespace.Xmlns + "soap", soap.NamespaceName),
                    new XAttribute(XNamespace.Xmlns + "xsi", xsi.NamespaceName),
                    new XAttribute(XNamespace.Xmlns + "xsd", "http://www.w3.org/2001/XMLSchema"),
                    new XAttribute(XNamespace.Xmlns + "tns", operationNamespace.NamespaceName),
                    new XElement(
                        soap + "Body",
                        new XElement(
                            operationNamespace + $"{operation.Name.LocalName}Response",
                            payload))));

            return CompleteSoapCatalogOperation(scope, Results.Content(
                GeoServicesSoapNamespaces.SerializeResponse(response),
                contentType: SoapContentTypeFor(soap),
                contentEncoding: Encoding.UTF8));
        }
        catch (SoapCatalogAccessException exception)
        {
            AppendChallengeIfUnauthorized(context, exception.StatusCode);
            return CompleteSoapCatalogOperation(scope, GeoServicesSoapProtocol.CreateSoapFault(
                exception.StatusCode == StatusCodes.Status401Unauthorized
                    ? "Authentication is required to discover these services."
                    : "The calling principal is not authorized to discover these services.",
                exception.StatusCode,
                soap));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        // honua-allow: HN0006a Catalog projection uses HideMaskedFieldsUnlessRefusedAsync, which catches ResourceAccessDeniedException internally.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            GeoservicesCatalogEndpointLogging.LogSoapCatalogOperationFailed(
                logger,
                operation.Name.LocalName,
                exception);
            var result = CompleteSoapCatalogOperation(scope, GeoServicesSoapProtocol.CreateSoapFault(
                "The SOAP services catalog is temporarily unavailable.",
                StatusCodes.Status503ServiceUnavailable,
                soap));
            scope.RecordException(exception);
            return result;
        }
    }

    private static bool IsSupportedSoapCatalogOperation(string operationName)
        => operationName is "GetServiceDescriptions"
            or "GetServiceDescriptionsEx"
            or "GetFolders"
            or "GetMessageVersion"
            or "GetMessageFormats"
            or "GetTokenServiceURL"
            or "RequiresTokens";

    private static IResult CompleteSoapCatalogOperation(HonuaTelemetryScope scope, IResult result)
    {
        var statusCode = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
        var succeeded = statusCode < StatusCodes.Status400BadRequest;
        scope.WithTag("http.response.status_code", statusCode)
            .WithTag("honua.result", succeeded ? "success" : "error");
        if (succeeded)
        {
            scope.SetSuccess(1);
        }
        else
        {
            scope.SetError();
        }

        return result;
    }

    private static async Task<IReadOnlyList<XElement>> BuildSoapServiceDescriptionsAsync(
        HttpContext context,
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        ILicenseStatusProvider licenseStatusProvider,
        ILogger logger,
        string? folderName)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        // The built-in Utilities folder is public even when the root directory is denied,
        // and it must not include denied graph services.
        if (PrintingToolsServiceCatalog.IsFolder(folderName))
        {
            return [CreateSoapServiceDescription(baseUrl, PrintingToolsServiceCatalog.CreateEntry(baseUrl))];
        }

        var projection = await BuildServiceDirectoryProjectionAsync(
            context,
            graphProvider,
            rasterStore,
            licenseStatusProvider,
            logger).ConfigureAwait(false);
        if (projection.AllImageServerProbesFailed)
        {
            throw new InvalidOperationException("All eligible ImageServer raster catalog probes failed.");
        }

        ThrowIfSoapAccessDenied(projection);

        // Preserve the established ImageServer-first record when one service name
        // publishes several protocol types; protocol-wide discovery adds siblings
        // without changing the existing SOAP catalog's primary description.
        return GeoServicesCatalogDirectory.InFolder(projection.Entries, string.IsNullOrWhiteSpace(folderName) ? null : folderName)
            .OrderBy(static entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entry => string.Equals(entry.Type, ImageServerProtocolName, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(static entry => entry.Type, StringComparer.Ordinal)
            .Select(entry => CreateSoapServiceDescription(baseUrl, entry))
            .ToArray();
    }

    private static XElement CreateSoapServiceDescription(string baseUrl, ServiceDirectoryEntry entry)
    {
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var escapedName = GeoServicesServiceUrls.EscapeName(entry.Name);
        var soapUrl = entry.Type is ImageServerProtocolName or GPServerProtocolName
            ? $"{baseUrl}/services/{escapedName}/{entry.Type}"
            : entry.Url;
        return new XElement(
            "ServiceDescription",
            new XAttribute(xsi + "type", "tns:ServiceDescription"),
            new XElement("Name", entry.Name),
            new XElement("Type", entry.Type),
            new XElement("Url", soapUrl),
            new XElement("RestUrl", entry.Url),
            new XElement("ParentType", string.Empty),
            new XElement("Capabilities", entry.SoapCapabilities ?? CapabilitiesFor(entry.Type)),
            new XElement("Description", string.Empty));
    }

    private static string CapabilitiesFor(string serviceType)
        => serviceType switch
        {
            FeatureServerProtocolName => "Query,Create,Update,Delete,Uploads,Editing",
            MapServerProtocolName => "Map,Query,Data",
            ImageServerProtocolName => "Image,Metadata",
            GPServerProtocolName => "SubmitJob,Execute",
            VectorTileServerProtocolName => "Tiles",
            SceneServerProtocolName => "Scene,Query",
            _ => string.Empty
        };

    private static XNamespace RequestedSoapNamespace(HttpRequest request)
        => string.Equals(
            request.ContentType?.Split(';', 2)[0].Trim(),
            "application/soap+xml",
            StringComparison.OrdinalIgnoreCase)
            ? Soap12EnvelopeNamespace
            : Soap11EnvelopeNamespace;

    private static string SoapContentTypeFor(XNamespace soap)
        => soap == Soap12EnvelopeNamespace ? Soap12ContentType : Soap11ContentType;
}
