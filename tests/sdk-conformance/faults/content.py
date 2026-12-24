# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Changes to what a response says: where its links lead and where its stream ends."""

from __future__ import annotations

from dataclasses import dataclass
import json
import re
from typing import Any, Callable, Iterator, NamedTuple
from urllib.parse import urljoin, urlsplit

Headers = list[tuple[str, str]]
LINKED_CONTENT = re.compile(r"json|xml|html", re.IGNORECASE)
LIMIT_MARK = "exceededTransferLimit"
COLUMNAR_CONTENT = re.compile(r"arrow|parquet", re.IGNORECASE)
NEXT_LINK_MEMBERS = ("@odata.nextLink", "nextLink", "next")
NEXT_LINK_HEADER = re.compile(
    r'<([^>]*)>(?=[^,]*;\s*rel=(?:"(?:[^"]*\s)?next(?:\s[^"]*)?"|next\s*(?:[;,]|$)))', re.IGNORECASE)
END_OF_EVENT = re.compile(rb"\r?\n\r?\n")


class Content(NamedTuple):
    headers: Headers
    body: bytes


def on_origin(url: str, origin: str, base: str) -> str:
    """The same path and query on another origin."""
    parts = urlsplit(urljoin(base, url))
    return origin + parts.path + (f"?{parts.query}" if parts.query else "")


def with_next_links(document: Any, change: Callable[[str], str]) -> Any:
    if isinstance(document, list):
        return [with_next_links(item, change) for item in document]
    if not isinstance(document, dict):
        return document
    changed = {
        name: change(value) if name in NEXT_LINK_MEMBERS and isinstance(value, str) else with_next_links(value, change)
        for name, value in document.items()}
    if document.get("rel") == "next" and isinstance(document.get("href"), str):
        changed["href"] = change(document["href"])
    return changed


def lead_to_origin(content: Content, origin: str, base: str) -> Content | None:
    """Point every next link at another origin, or return None when the response has none."""
    found: list[str] = []

    def change(url: str) -> str:
        found.append(url)
        return on_origin(url, origin, base)

    headers = [
        (name, NEXT_LINK_HEADER.sub(lambda link: f"<{change(link[1])}>", value) if name.lower() == "link" else value)
        for name, value in content.headers]
    body = content.body
    try:
        document = with_next_links(json.loads(body), change)
        body = json.dumps(document, ensure_ascii=False).encode("utf-8") if found else body
    except ValueError:
        pass
    return Content(headers, body) if found else None


def without_limit_mark(content: Content) -> Content | None:
    """The first rows of a layer without the note that more exist, or None when the response is not a part of one.

    A columnar file has no place for the note.
    """
    content_type = next((value for name, value in content.headers if name.lower() == "content-type"), "")
    if COLUMNAR_CONTENT.search(content_type):
        return content
    try:
        document = json.loads(content.body)
    except ValueError:
        return None
    if not isinstance(document, dict) or document.pop(LIMIT_MARK, None) is not True:
        return None
    return Content(content.headers, json.dumps(document, ensure_ascii=False).encode("utf-8"))


@dataclass(frozen=True)
class PathPrefix:
    """Moves the links a server builds from its public origin to the same origin and a path."""

    public_origin: str
    path: str

    def is_on(self, path: str) -> bool:
        return f"{path}/".startswith(self.path + "/")

    def add_to(self, text: str) -> str:
        unprefixed = re.escape(self.public_origin) + r"(?![0-9])(?!" + re.escape(self.path) + r"(?![^/\"'<>?\s]))"
        return re.sub(unprefixed, self.public_origin + self.path, text)

    def add_to_body(self, body: bytes) -> bytes:
        return self.add_to(body.decode("utf-8", "surrogateescape")).encode("utf-8", "surrogateescape")

    def add_to_headers(self, headers: Headers) -> Headers:
        return [(name, self._header_value(name.lower(), value)) for name, value in headers]

    def _header_value(self, name: str, value: str) -> str:
        if name == "location" and value.startswith("/") and not value.startswith("//"):
            return self.path + value
        return self.add_to(value) if name in ("location", "link", "content-location") else value


class StreamCut(Exception):
    """The cut point of a stream was reached."""


def cut_after_bytes(chunks: Iterator[bytes], limit: int) -> Iterator[bytes]:
    """The bytes before the cut, and then StreamCut. A stream that ends earlier just ends."""
    for chunk in chunks:
        if len(chunk) > limit:
            yield chunk[:limit]
            raise StreamCut
        yield chunk
        limit -= len(chunk)


def events_in(chunks: Iterator[bytes]) -> Iterator[bytes]:
    """Whole server-sent events, and at the end whatever follows the last of them."""
    pending = b""
    for chunk in chunks:
        pending += chunk
        while end := END_OF_EVENT.search(pending):
            yield pending[:end.end()]
            pending = pending[end.end():]
    yield pending


def cut_after_events(chunks: Iterator[bytes], text: bytes, missing: int) -> Iterator[bytes]:
    """The events up to the last wanted one that contains the text, and then StreamCut."""
    for event in events_in(chunks):
        yield event
        missing -= END_OF_EVENT.search(event) is not None and text in event
        if missing == 0:
            raise StreamCut
