# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Validate a JSON document with the JSON Schema keywords scenarios.schema.json uses.

A keyword this module does not implement is an error, so the schema cannot promise a check that
never runs. In a pattern, $ is the end of the text, as in ECMAScript. The extension keyword x-uniqueBy lists members whose values must differ between the
items of an array, which standard JSON Schema cannot express. JSON has no infinite or not-a-number
values, so a document that holds one is loaded as an error and never validates.
"""

from __future__ import annotations

from dataclasses import dataclass
import json
import math
import re
from typing import Any, Iterator

PATTERN_TOKEN = re.compile(r"\\.|\[(?:\\.|[^\]\\])*\]|\$", re.DOTALL)
ANNOTATIONS = {"$schema", "$defs", "title", "description"}


def is_number(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool) or isinstance(value, float) and math.isfinite(value)


def is_json(value: Any) -> bool:
    if isinstance(value, dict):
        return all(isinstance(name, str) and is_json(member) for name, member in value.items())
    if isinstance(value, list):
        return all(is_json(item) for item in value)
    return value is None or isinstance(value, (bool, str)) or is_number(value)


def load_json(text: str) -> Any:
    """Parse JSON, refusing the constants and overflowing numbers Python turns into non-finite values."""
    def finite(literal: str) -> float:
        number = float(literal)
        if not math.isfinite(number):
            raise ValueError(f"{literal} is not a finite JSON number")
        return number

    return json.loads(text, parse_constant=finite, parse_float=finite)


TYPES = {
    "object": lambda value: isinstance(value, dict),
    "array": lambda value: isinstance(value, list),
    "string": lambda value: isinstance(value, str),
    "boolean": lambda value: isinstance(value, bool),
    "integer": lambda value: isinstance(value, int) and not isinstance(value, bool),
    "number": is_number,
}


def canonical(value: Any) -> Any:
    """A hashable form in which two values are equal exactly when JSON Schema says they are."""
    if isinstance(value, dict):
        return "object", frozenset((name, canonical(member)) for name, member in value.items())
    if isinstance(value, list):
        return "array", tuple(canonical(item) for item in value)
    return "boolean" if isinstance(value, bool) else "scalar", value


def all_distinct(values: list[Any]) -> bool:
    return len({canonical(value) for value in values}) == len(values)


def matches(pattern: str, text: str) -> bool:
    """Search with $ as the end of the text; Python alone also accepts a line feed after it."""
    python_pattern = PATTERN_TOKEN.sub(lambda token: r"\Z" if token.group() == "$" else token.group(), pattern)
    return re.search(python_pattern, text) is not None


SIMPLE_KEYWORDS = {
    "enum": lambda value, allowed: canonical(value) in {canonical(item) for item in allowed},
    "const": lambda value, constant: canonical(value) == canonical(constant),
    "pattern": lambda value, pattern: not isinstance(value, str) or matches(pattern, value),
    "minLength": lambda value, length: not isinstance(value, str) or len(value) >= length,
    "minItems": lambda value, length: not isinstance(value, list) or len(value) >= length,
    "minProperties": lambda value, length: not isinstance(value, dict) or len(value) >= length,
    "minimum": lambda value, bound: not TYPES["number"](value) or value >= bound,
    "exclusiveMinimum": lambda value, bound: not TYPES["number"](value) or value > bound,
    "uniqueItems": lambda value, unique: not unique or not isinstance(value, list) or all_distinct(value),
    "x-uniqueBy": lambda value, members: not isinstance(value, list)
    or all(all_distinct([item[member] for item in value if isinstance(item, dict) and member in item]) for member in members),
}


@dataclass(frozen=True)
class ValidationContext:
    root: dict[str, Any]
    path: str = "$"

    def child(self, suffix: str) -> ValidationContext:
        return ValidationContext(self.root, f"{self.path}{suffix}")


def _type_errors(value: Any, argument: Any, context: ValidationContext) -> Iterator[str]:
    allowed = argument if isinstance(argument, list) else [argument]
    if not any(TYPES[name](value) for name in allowed):
        yield f"{context.path} is not of type {' or '.join(allowed)}"


def _not_errors(value: Any, argument: dict[str, Any], context: ValidationContext) -> Iterator[str]:
    if next(schema_errors(value, argument, context), None) is None:
        yield f"{context.path} matches a schema it must not match"


def _required_errors(value: Any, argument: list[str], context: ValidationContext) -> Iterator[str]:
    if isinstance(value, dict):
        yield from (f"{context.path} lacks {name}" for name in argument if name not in value)


def _property_errors(value: Any, argument: dict[str, dict[str, Any]], context: ValidationContext) -> Iterator[str]:
    if isinstance(value, dict):
        for name in argument.keys() & value.keys():
            yield from schema_errors(value[name], argument[name], context.child(f".{name}"))


def _additional_property_errors(value: Any, schema: dict[str, Any], context: ValidationContext) -> Iterator[str]:
    if not isinstance(value, dict):
        return
    argument = schema["additionalProperties"]
    for name in value.keys() - schema.get("properties", {}).keys():
        if argument is False:
            yield f"{context.path} has the undeclared property {name}"
        else:
            yield from schema_errors(value[name], argument, context.child(f".{name}"))


def _item_errors(value: Any, argument: dict[str, Any], context: ValidationContext) -> Iterator[str]:
    if isinstance(value, list):
        for index, item in enumerate(value):
            yield from schema_errors(item, argument, context.child(f"[{index}]"))


def _one_of_errors(value: Any, argument: list[dict[str, Any]], context: ValidationContext) -> Iterator[str]:
    match_count = sum(not any(schema_errors(value, option, context)) for option in argument)
    if match_count != 1:
        yield f"{context.path} matches {match_count} of the allowed forms instead of one"


KEYWORD_HANDLERS = {
    "$ref": lambda value, argument, context: schema_errors(
        value, resolve_reference(context.root, argument), context),
    "type": _type_errors,
    "not": _not_errors,
    "required": _required_errors,
    "properties": _property_errors,
    "items": _item_errors,
    "oneOf": _one_of_errors,
}


def schema_errors(
    value: Any,
    schema: dict[str, Any],
    context: ValidationContext | None = None,
) -> Iterator[str]:
    if context is None:
        context = ValidationContext(schema)
        if not is_json(value):
            yield f"{context.path} holds a value that JSON cannot represent"
            return
    for keyword, argument in schema.items():
        if keyword in ANNOTATIONS:
            continue
        if keyword == "additionalProperties":
            yield from _additional_property_errors(value, schema, context)
        elif keyword in KEYWORD_HANDLERS:
            yield from KEYWORD_HANDLERS[keyword](value, argument, context)
        elif keyword in SIMPLE_KEYWORDS:
            if not SIMPLE_KEYWORDS[keyword](value, argument):
                yield f"{context.path} fails {keyword} {argument}"
        else:
            raise ValueError(f"unsupported schema keyword {keyword}")


def resolve_reference(root: dict[str, Any], reference: str) -> dict[str, Any]:
    target: Any = root
    for segment in reference.removeprefix("#/").split("/"):
        target = target[segment]
    return target
