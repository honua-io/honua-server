# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Validate a JSON document with the JSON Schema keywords scenarios.schema.json uses.

A keyword this module does not implement is an error, so the schema cannot promise a check that
never runs.
"""

from __future__ import annotations

import json
import re
from typing import Any, Iterator

ANNOTATIONS = {"$schema", "$defs", "title", "description"}
TYPES = {
    "object": lambda value: isinstance(value, dict),
    "array": lambda value: isinstance(value, list),
    "string": lambda value: isinstance(value, str),
    "boolean": lambda value: isinstance(value, bool),
    "integer": lambda value: isinstance(value, int) and not isinstance(value, bool),
    "number": lambda value: isinstance(value, (int, float)) and not isinstance(value, bool),
}
SIMPLE_KEYWORDS = {
    "enum": lambda value, allowed: value in allowed,
    "const": lambda value, constant: value == constant,
    "pattern": lambda value, pattern: not isinstance(value, str) or re.search(pattern, value) is not None,
    "minLength": lambda value, length: not isinstance(value, str) or len(value) >= length,
    "minItems": lambda value, length: not isinstance(value, list) or len(value) >= length,
    "minProperties": lambda value, length: not isinstance(value, dict) or len(value) >= length,
    "minimum": lambda value, bound: not TYPES["number"](value) or value >= bound,
    "exclusiveMinimum": lambda value, bound: not TYPES["number"](value) or value > bound,
    "uniqueItems": lambda value, unique: not unique or not isinstance(value, list)
    or len({json.dumps(item, sort_keys=True) for item in value}) == len(value),
}


def schema_errors(value: Any, schema: dict[str, Any], root: dict[str, Any] | None = None, path: str = "$") -> Iterator[str]:
    root = root if root is not None else schema
    for keyword, argument in schema.items():
        if keyword in ANNOTATIONS:
            continue
        if keyword == "$ref":
            yield from schema_errors(value, resolve_reference(root, argument), root, path)
        elif keyword == "type":
            allowed = argument if isinstance(argument, list) else [argument]
            if not any(TYPES[name](value) for name in allowed):
                yield f"{path} is not of type {' or '.join(allowed)}"
        elif keyword == "required":
            if isinstance(value, dict):
                yield from (f"{path} lacks {name}" for name in argument if name not in value)
        elif keyword == "properties":
            if isinstance(value, dict):
                for name in argument.keys() & value.keys():
                    yield from schema_errors(value[name], argument[name], root, f"{path}.{name}")
        elif keyword == "additionalProperties":
            if isinstance(value, dict):
                for name in value.keys() - schema.get("properties", {}).keys():
                    if argument is False:
                        yield f"{path} has the undeclared property {name}"
                    else:
                        yield from schema_errors(value[name], argument, root, f"{path}.{name}")
        elif keyword == "items":
            if isinstance(value, list):
                for index, item in enumerate(value):
                    yield from schema_errors(item, argument, root, f"{path}[{index}]")
        elif keyword == "oneOf":
            matches = sum(not any(schema_errors(value, option, root, path)) for option in argument)
            if matches != 1:
                yield f"{path} matches {matches} of the allowed forms instead of one"
        elif keyword in SIMPLE_KEYWORDS:
            if not SIMPLE_KEYWORDS[keyword](value, argument):
                yield f"{path} fails {keyword} {argument}"
        else:
            raise ValueError(f"unsupported schema keyword {keyword}")


def resolve_reference(root: dict[str, Any], reference: str) -> dict[str, Any]:
    target: Any = root
    for segment in reference.removeprefix("#/").split("/"):
        target = target[segment]
    return target
