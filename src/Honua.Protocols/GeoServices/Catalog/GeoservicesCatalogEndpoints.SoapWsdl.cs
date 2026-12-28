// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Shared.Services;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.GeoServices.Soap;

namespace Honua.Protocols.GeoServices.Catalog;

internal static partial class GeoservicesCatalogEndpoints
{
    // The desktop GSR client's site-root connection form probes GET /services before it posts
    // catalog operations, so the bare form answers with the same contract as ?wsdl.
    private static IResult HandleGetSoapCatalogWsdl(HttpContext context)
    {
        XNamespace wsdl = "http://schemas.xmlsoap.org/wsdl/";
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        XNamespace soap11 = "http://schemas.xmlsoap.org/wsdl/soap/";
        XNamespace soap12 = "http://schemas.xmlsoap.org/wsdl/soap12/";
        XNamespace serviceNamespace = GeoServicesSoapNamespaces.Current;
        var operations = new[]
        {
            "GetServiceDescriptions",
            "GetServiceDescriptionsEx",
            "GetFolders",
            "GetMessageVersion",
            "GetMessageFormats",
            "GetTokenServiceURL",
            "RequiresTokens"
        };

        var schema = new XElement(
            xs + "schema",
            new XAttribute("targetNamespace", serviceNamespace.NamespaceName),
            new XAttribute("elementFormDefault", "qualified"),
            new XElement(
                xs + "complexType",
                new XAttribute("name", "ServiceDescription"),
                new XElement(
                    xs + "sequence",
                    SoapCatalogSchemaElement(xs, "Name", "xs:string"),
                    SoapCatalogSchemaElement(xs, "Type", "xs:string"),
                    SoapCatalogSchemaElement(xs, "Url", "xs:anyURI"),
                    new XElement(
                        xs + "element",
                        new XAttribute("name", "RestUrl"),
                        new XAttribute("type", "xs:anyURI"),
                        new XAttribute("minOccurs", "0")),
                    SoapCatalogSchemaElement(xs, "ParentType", "xs:string"),
                    SoapCatalogSchemaElement(xs, "Capabilities", "xs:string"),
                    SoapCatalogSchemaElement(xs, "Description", "xs:string"))),
            new XElement(
                xs + "complexType",
                new XAttribute("name", "ArrayOfServiceDescription"),
                new XElement(
                    xs + "sequence",
                    new XElement(
                        xs + "element",
                        new XAttribute("name", "ServiceDescription"),
                        new XAttribute("type", "e:ServiceDescription"),
                        new XAttribute("minOccurs", "0"),
                        new XAttribute("maxOccurs", "unbounded")))));

        foreach (var operation in operations)
        {
            var requestSequence = operation == "GetServiceDescriptionsEx"
                ? new XElement(
                    xs + "sequence",
                    new XElement(
                        xs + "element",
                        new XAttribute("name", "folderName"),
                        new XAttribute("type", "xs:string"),
                        new XAttribute("minOccurs", "0")))
                : new XElement(xs + "sequence");
            var responseType = operation is "GetServiceDescriptions" or "GetServiceDescriptionsEx"
                ? "e:ArrayOfServiceDescription"
                : operation == "RequiresTokens" ? "xs:boolean" : "xs:string";
            schema.Add(
                new XElement(
                    xs + "element",
                    new XAttribute("name", operation),
                    new XElement(xs + "complexType", requestSequence)),
                new XElement(
                    xs + "element",
                    new XAttribute("name", operation + "Response"),
                    new XElement(
                        xs + "complexType",
                        new XElement(
                            xs + "sequence",
                            new XElement(
                                xs + "element",
                                new XAttribute("name", operation + "Result"),
                                new XAttribute("type", responseType))))));
        }

        var definitions = new XElement(
            wsdl + "definitions",
            new XAttribute(XNamespace.Xmlns + "wsdl", wsdl.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xs", xs.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "soap", soap11.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "soap12", soap12.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "e", serviceNamespace.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "tns", serviceNamespace.NamespaceName),
            new XAttribute("targetNamespace", serviceNamespace.NamespaceName),
            new XElement(wsdl + "types", schema));

        foreach (var operation in operations)
        {
            definitions.Add(
                SoapCatalogWsdlMessage(wsdl, operation, operation),
                SoapCatalogWsdlMessage(wsdl, operation + "Response", operation + "Response"));
        }

        definitions.Add(SoapCatalogPortType(wsdl, operations));
        definitions.Add(SoapCatalogBinding(wsdl, soap11, operations, "ServiceCatalogSoap", "binding"));
        definitions.Add(SoapCatalogBinding(wsdl, soap12, operations, "ServiceCatalogSoap12", "binding"));

        var address = BaseUrlResolver.GetBaseUrl(context).TrimEnd('/') + "/services";
        definitions.Add(
            new XElement(
                wsdl + "service",
                new XAttribute("name", "ServiceCatalog"),
                SoapCatalogPort(wsdl, soap11, "ServiceCatalogSoap", "tns:ServiceCatalogSoap", address),
                SoapCatalogPort(wsdl, soap12, "ServiceCatalogSoap12", "tns:ServiceCatalogSoap12", address)));

        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), definitions);
        return Results.Content(
            OutputXmlWriter.Serialize(document),
            contentType: Soap11ContentType,
            contentEncoding: Encoding.UTF8);
    }

    private static XElement SoapCatalogSchemaElement(XNamespace xs, string name, string type)
        => new(xs + "element", new XAttribute("name", name), new XAttribute("type", type));

    private static XElement SoapCatalogWsdlMessage(XNamespace wsdl, string messageName, string elementName)
        => new(
            wsdl + "message",
            new XAttribute("name", messageName),
            new XElement(
                wsdl + "part",
                new XAttribute("name", "parameters"),
                new XAttribute("element", "e:" + elementName)));

    private static XElement SoapCatalogPortType(XNamespace wsdl, IEnumerable<string> operations)
        => new(
            wsdl + "portType",
            new XAttribute("name", "ServiceCatalogPortType"),
            operations.Select(operation => new XElement(
                wsdl + "operation",
                new XAttribute("name", operation),
                new XElement(wsdl + "input", new XAttribute("message", "tns:" + operation)),
                new XElement(wsdl + "output", new XAttribute("message", "tns:" + operation + "Response")))));

    private static XElement SoapCatalogBinding(
        XNamespace wsdl,
        XNamespace soap,
        IEnumerable<string> operations,
        string name,
        string bindingElementName)
        => new(
            wsdl + "binding",
            new XAttribute("name", name),
            new XAttribute("type", "tns:ServiceCatalogPortType"),
            new XElement(soap + bindingElementName, new XAttribute("style", "document"), new XAttribute("transport", "http://schemas.xmlsoap.org/soap/http")),
            operations.Select(operation => new XElement(
                wsdl + "operation",
                new XAttribute("name", operation),
                new XElement(soap + "operation", new XAttribute("soapAction", $"{GeoServicesSoapNamespaces.Current}/{operation}")),
                new XElement(wsdl + "input", new XElement(soap + "body", new XAttribute("use", "literal"))),
                new XElement(wsdl + "output", new XElement(soap + "body", new XAttribute("use", "literal"))))));

    private static XElement SoapCatalogPort(
        XNamespace wsdl,
        XNamespace soap,
        string name,
        string binding,
        string address)
        => new(
            wsdl + "port",
            new XAttribute("name", name),
            new XAttribute("binding", binding),
            new XElement(soap + "address", new XAttribute("location", address)));
}
