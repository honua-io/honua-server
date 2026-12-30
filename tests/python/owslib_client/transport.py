# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Bind the canonical transport observation to the configured deployment."""
import json
import re
import xml.etree.ElementTree as ET
from ipaddress import ip_address
from urllib.parse import unquote, urlsplit

from owslib.util import http_get


def _url_identity(value):
    assert isinstance(value, str) and value, "service URL must be nonempty"
    assert not any(c.isspace() or ord(c) < 32 or ord(c) == 127 for c in value), "invalid URL whitespace"
    assert not set('"<>`{}|^').intersection(value), "invalid URL characters"
    assert "\\" not in value and not re.search(r"%(?![0-9a-fA-F]{2})", value), "invalid URL encoding"
    try:
        parsed = urlsplit(value)
        port = parsed.port
        host = parsed.hostname
    except ValueError as error:
        raise AssertionError("malformed service URL") from error
    assert parsed.scheme in {"http", "https"} and host, "service URL must be absolute HTTP(S)"
    assert parsed.username is None and parsed.password is None, "URL credentials are forbidden"
    assert not parsed.fragment, "URL fragments are forbidden"
    assert not parsed.netloc.endswith(":"), "empty URL port"
    assert port is None or 1 <= port <= 65535, "invalid URL port"
    if ":" in host:
        try:
            ip_address(host)
        except ValueError as error:
            raise AssertionError("invalid URL host") from error
    else:
        assert len(host) <= 253 and all(
            re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", label)
            for label in host.split(".")
        ), "invalid URL host"
    path = unquote(parsed.path)
    assert "\\" not in path and not any(c.isspace() or ord(c) < 32 for c in path), "invalid URL path"
    assert not {".", ".."}.intersection(path.split("/")), "URL path traversal"
    return parsed, (parsed.scheme, host, port or (443 if parsed.scheme == "https" else 80)), path


def _capabilities_endpoints(payload, service, version):
    """Require a bounded, well-formed capabilities document for this protocol."""
    assert isinstance(payload, bytes) and 0 < len(payload) <= 4 * 1024 * 1024, "unusable capabilities body"
    assert b"<!DOCTYPE" not in payload.upper() and b"<!ENTITY" not in payload.upper(), "capabilities DTD is forbidden"
    tags = {
        "WFS": ("{http://www.opengis.net/wfs/2.0}WFS_Capabilities", "GetFeature"),
        "WMS": ("{http://www.opengis.net/wms}WMS_Capabilities", "GetMap"),
        "WMTS": ("{http://www.opengis.net/wmts/1.0}Capabilities", "GetTile"),
    }
    try:
        root = ET.fromstring(payload)
    except ET.ParseError as error:
        raise AssertionError("malformed capabilities XML") from error
    expected_tag, read_operation = tags[service]
    assert root.tag == expected_tag and root.get("version") == version, "wrong capabilities protocol/version"
    ns = {"ows": "http://www.opengis.net/ows/1.1", "wms": "http://www.opengis.net/wms"}
    operations = (root.findall("wms:Capability/wms:Request/*", ns) if service == "WMS"
                  else root.findall("ows:OperationsMetadata/ows:Operation", ns))
    named = {}
    for operation in operations:
        name = operation.tag.rsplit("}", 1)[-1] if service == "WMS" else operation.get("name")
        methods = (operation.findall("wms:DCPType/wms:HTTP/*/wms:OnlineResource", ns) if service == "WMS"
                   else operation.findall("ows:DCP/ows:HTTP/*", ns))
        named[name] = [method.get("{http://www.w3.org/1999/xlink}href") for method in methods]
    assert named.get("GetCapabilities") and named.get(read_operation), "capabilities lack required operation endpoints"
    return [url for urls in named.values() for url in urls]


def _origin_checker(base_url):
    configured, expected, prefix = _url_identity(base_url)
    assert not configured.query, "configured base URL must not contain a query"
    prefix = prefix.rstrip("/")

    def check(value):
        _, origin, path = _url_identity(value)
        assert origin == expected, "service URL differs from configured transport/origin"
        assert not prefix or path == prefix or path.startswith(prefix + "/"), "service URL escapes configured mount"

    return expected, check


def _landing_page_link_hrefs(links):
    assert isinstance(links, list) and links, "landing page advertised no links"
    rels = set()
    hrefs = []
    for link in links:
        assert isinstance(link, dict), "landing page link must be an object"
        href = link.get("href")
        assert isinstance(href, str) and href, "landing page link missing href"
        rel = link.get("rel")
        if isinstance(rel, str):
            rels.add(rel)
        hrefs.append(href)
    assert {"self", "conformance", "data"} <= rels, "landing page lacks required link relations"
    return hrefs


def _landing_page_endpoints(payload):
    """Require a bounded, well-formed OGC API landing page JSON document."""
    assert isinstance(payload, bytes) and 0 < len(payload) <= 4 * 1024 * 1024, "unusable landing page body"
    try:
        document = json.loads(payload.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise AssertionError("malformed landing page JSON") from error
    assert isinstance(document, dict), "landing page JSON must be an object"
    return _landing_page_link_hrefs(document.get("links"))


def record_transport(base_url, client, collector, service):
    """Verify configured/advertised origin and a redirect-free OWSLib request.

    HTTP compose remains explicitly non-TLS. HTTPS requires the actual
    OWSLib request to succeed with normal certificate verification enabled.
    """
    versions = {"WFS": "2.0.0", "WMS": "1.3.0", "WMTS": "1.0.0"}
    assert service in versions, "unsupported transport probe protocol"
    expected, check = _origin_checker(base_url)

    check(client.url)
    operations = client.operations
    assert operations, "client advertised no operations"
    endpoints = [method.get("url") for operation in operations for method in operation.methods]
    assert endpoints, "client advertised no operation endpoints"
    for endpoint in endpoints:
        check(endpoint)

    version = versions[service]
    assert client.identification.version == version, "unexpected canonical-client protocol version"
    # OWSLib's http_get preserves requests' allow_redirects/verify arguments.
    # Do not follow an advertised downgrade or redirect before recording TLS.
    with http_get(
        client.url,
        params={"SERVICE": service, "REQUEST": "GetCapabilities", "VERSION": version},
        timeout=30, verify=True, allow_redirects=False,
    ) as response:
        assert response.status_code == 200, "transport probe must return HTTP 200 without redirects"
        assert not response.history, "transport probe followed a redirect"
        check(response.url)
        for endpoint in _capabilities_endpoints(response.content, service, version):
            check(endpoint)

    scheme = expected[0]
    collector.record(
        "CERT-CONN-02", "pass" if scheme == "https" else "not-applicable",
        notes=(
            f"OWSLib well-formed capabilities request returned HTTP 200 with redirects disabled; client and "
            f"{len(endpoints)} advertised endpoints match the configured {scheme} origin. "
            + ("HTTPS certificate verification was enabled."
               if scheme == "https" else "Configured HTTP has no TLS handshake; this is not TLS proof.")
        ),
        evidence_ref=client.url,
    )


def record_ogc_api_transport(base_url, client, collector):
    """Verify configured/advertised origin and a redirect-free OGC API landing-page probe."""
    expected, check = _origin_checker(base_url)

    check(client.url)
    client_links = _landing_page_link_hrefs(getattr(client, "links", None))
    for href in client_links:
        check(href)

    parsed_client_url, _, _ = _url_identity(client.url)
    probe_url = (
        client.url[:-1]
        if parsed_client_url.path != "/" and not parsed_client_url.query and client.url.endswith("/")
        else client.url
    )
    with http_get(
        probe_url,
        params={"f": "json"},
        timeout=30, verify=True, allow_redirects=False,
    ) as response:
        assert response.status_code == 200, "transport probe must return HTTP 200 without redirects"
        assert not response.history, "transport probe followed a redirect"
        check(response.url)
        for href in _landing_page_endpoints(response.content):
            check(href)

    scheme = expected[0]
    collector.record(
        "CERT-CONN-02", "pass" if scheme == "https" else "not-applicable",
        notes=(
            f"OWSLib OGC API landing-page request returned HTTP 200 with redirects disabled; client and "
            f"{len(client_links)} advertised links match the configured {scheme} origin. "
            + ("HTTPS certificate verification was enabled."
               if scheme == "https" else "Configured HTTP has no TLS handshake; this is not TLS proof.")
        ),
        evidence_ref=client.url,
    )
