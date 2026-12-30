# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Minimal HTTP test doubles for in-process Python assertion controls."""
from __future__ import annotations

import json

UNAVAILABLE_503_ENVELOPE: dict[str, object] = {
    "error": {
        "code": 503,
        "message": "Service Unavailable",
        "details": ["dependency-unavailable", "missingDependency: system-database"],
    }
}


class FakeHttpResponse:
    def __init__(
        self,
        status_code: int,
        payload: object = None,
        headers: dict[str, str] | None = None,
    ) -> None:
        self.status_code = status_code
        self._payload = payload
        default_headers = {"content-type": "application/json"}
        if headers is not None:
            default_headers = {k.lower(): v for k, v in headers.items()}
        self.headers = default_headers
        if isinstance(payload, bytes):
            self.content = payload
            self.text = ""
        else:
            self.text = "" if payload is None else json.dumps(payload)
            self.content = self.text.encode("utf-8")

    def json(self) -> object:
        return self._payload


class FakeHttpClient:
    def __init__(
        self,
        *,
        get_responses: list[FakeHttpResponse] | None = None,
        post_responses: list[FakeHttpResponse] | None = None,
    ) -> None:
        self._get_responses = list(get_responses or [])
        self._post_responses = list(post_responses or [])
        self.get_calls: list[tuple[str, dict[str, object] | None]] = []
        self.get_headers: list[dict[str, str] | None] = []
        self.post_calls: list[tuple[str, dict[str, object] | None]] = []

    def get(
        self,
        url: str,
        params: dict[str, object] | None = None,
        headers: dict[str, str] | None = None,
    ) -> FakeHttpResponse:
        self.get_calls.append((url, params))
        self.get_headers.append(headers)
        return self._get_responses.pop(0)

    def post(self, url: str, data: dict[str, object] | None = None) -> FakeHttpResponse:
        self.post_calls.append((url, data))
        return self._post_responses.pop(0)
