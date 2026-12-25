// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.Stac;

internal static class StacOpenApiDocument
{
    internal const string Json = """
        {
          "openapi": "3.0.3",
          "info": { "title": "Honua STAC API", "description": "STAC API surface for Honua geospatial discovery.", "version": "1.0.0" },
          "paths": {
            "/stac": {
              "get": {
                "operationId": "getStacCatalog",
                "summary": "STAC root catalog",
                "responses": {
                  "200": {
                    "description": "STAC Catalog",
                    "content": { "application/json": { "schema": { "type": "object" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/conformance": {
              "get": {
                "operationId": "getStacConformance",
                "summary": "STAC conformance declaration",
                "responses": {
                  "200": {
                    "description": "Conformance declaration",
                    "content": { "application/json": { "schema": { "type": "object" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/collections": {
              "get": {
                "operationId": "getStacCollections",
                "summary": "STAC collections",
                "responses": {
                  "200": {
                    "description": "STAC Collections response",
                    "content": { "application/json": { "schema": { "type": "object" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/collections/{collectionId}": {
              "get": {
                "operationId": "getStacCollection",
                "summary": "STAC collection",
                "parameters": [ { "$ref": "#/components/parameters/collectionId" } ],
                "responses": {
                  "200": {
                    "description": "STAC Collection",
                    "content": { "application/json": { "schema": { "type": "object" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" },
                  "404": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/collections/{collectionId}/items": {
              "get": {
                "operationId": "getStacItems",
                "summary": "STAC collection items",
                "parameters": [
                  { "$ref": "#/components/parameters/collectionId" },
                  { "$ref": "#/components/parameters/limit" },
                  { "$ref": "#/components/parameters/offset" },
                  { "$ref": "#/components/parameters/bbox" },
                  { "$ref": "#/components/parameters/datetime" }
                ],
                "responses": {
                  "200": {
                    "description": "STAC ItemCollection",
                    "content": { "application/geo+json": { "schema": { "$ref": "#/components/schemas/itemCollection" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" },
                  "404": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/collections/{collectionId}/items/{itemId}": {
              "get": {
                "operationId": "getStacItem",
                "summary": "STAC item",
                "parameters": [ { "$ref": "#/components/parameters/collectionId" }, { "$ref": "#/components/parameters/itemId" } ],
                "responses": {
                  "200": {
                    "description": "STAC Item",
                    "content": { "application/geo+json": { "schema": { "type": "object" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" },
                  "404": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/queryables": {
              "get": {
                "operationId": "getStacQueryables",
                "summary": "STAC catalog queryables",
                "responses": {
                  "200": {
                    "description": "Queryables JSON Schema",
                    "content": { "application/schema+json": { "schema": { "type": "object" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/collections/{collectionId}/queryables": {
              "get": {
                "operationId": "getStacCollectionQueryables",
                "summary": "STAC collection queryables",
                "parameters": [ { "$ref": "#/components/parameters/collectionId" } ],
                "responses": {
                  "200": {
                    "description": "Queryables JSON Schema",
                    "content": { "application/schema+json": { "schema": { "type": "object" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" },
                  "404": { "$ref": "#/components/responses/error" }
                }
              }
            },
            "/stac/search": {
              "get": {
                "operationId": "getStacSearch",
                "summary": "STAC item search",
                "parameters": [
                  { "$ref": "#/components/parameters/limit" },
                  { "$ref": "#/components/parameters/offset" },
                  { "$ref": "#/components/parameters/bbox" },
                  { "$ref": "#/components/parameters/datetime" },
                  { "$ref": "#/components/parameters/intersects" },
                  { "$ref": "#/components/parameters/ids" },
                  { "$ref": "#/components/parameters/collections" },
                  { "$ref": "#/components/parameters/fields" },
                  { "$ref": "#/components/parameters/sortby" },
                  { "$ref": "#/components/parameters/filter" },
                  { "$ref": "#/components/parameters/filterLang" },
                  { "$ref": "#/components/parameters/filterCrs" }
                ],
                "responses": {
                  "200": {
                    "description": "STAC ItemCollection",
                    "content": { "application/geo+json": { "schema": { "$ref": "#/components/schemas/itemCollection" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" }
                }
              },
              "post": {
                "operationId": "postStacSearch",
                "summary": "STAC item search",
                "requestBody": {
                  "required": true,
                  "content": { "application/json": { "schema": { "$ref": "#/components/schemas/searchBody" } } }
                },
                "responses": {
                  "200": {
                    "description": "STAC ItemCollection",
                    "content": { "application/geo+json": { "schema": { "$ref": "#/components/schemas/itemCollection" } } }
                  },
                  "400": { "$ref": "#/components/responses/error" },
                  "401": { "$ref": "#/components/responses/error" },
                  "403": { "$ref": "#/components/responses/error" },
                  "500": { "$ref": "#/components/responses/error" },
                  "503": { "$ref": "#/components/responses/error" },
                  "415": { "$ref": "#/components/responses/error" }
                }
              }
            }
          },
          "components": {
            "parameters": {
              "collectionId": { "name": "collectionId", "in": "path", "required": true, "schema": { "type": "string" } },
              "itemId": { "name": "itemId", "in": "path", "required": true, "schema": { "type": "string" } },
              "limit": {
                "name": "limit",
                "in": "query",
                "description": "The most items to return in one page. A value above the maximum of the server returns that maximum.",
                "schema": { "type": "integer", "minimum": 1, "default": 10 }
              },
              "offset": {
                "name": "offset",
                "in": "query",
                "description": "The number of items to skip. A next link carries it.",
                "schema": { "type": "integer", "minimum": 0 }
              },
              "bbox": {
                "name": "bbox",
                "in": "query",
                "description": "West, south, east and north, with an optional minimum and maximum height, in CRS84 degrees.",
                "style": "form",
                "explode": false,
                "schema": { "type": "array", "minItems": 4, "maxItems": 6, "items": { "type": "number" } }
              },
              "datetime": {
                "name": "datetime",
                "in": "query",
                "description": "An RFC 3339 instant, or an interval of two instants separated by a slash; '..' is an open end.",
                "schema": { "type": "string" }
              },
              "intersects": {
                "name": "intersects",
                "in": "query",
                "description": "A GeoJSON geometry. It cannot be combined with bbox.",
                "schema": { "type": "string" }
              },
              "ids": {
                "name": "ids",
                "in": "query",
                "style": "form",
                "explode": false,
                "schema": { "type": "array", "items": { "type": "string" } }
              },
              "collections": {
                "name": "collections",
                "in": "query",
                "style": "form",
                "explode": false,
                "schema": { "type": "array", "items": { "type": "string" } }
              },
              "fields": {
                "name": "fields",
                "in": "query",
                "description": "Comma-separated item fields to return; a leading minus leaves a field out.",
                "schema": { "type": "string" }
              },
              "sortby": {
                "name": "sortby",
                "in": "query",
                "description": "Comma-separated fields to sort by; a leading minus sorts descending.",
                "schema": { "type": "string" }
              },
              "filter": { "name": "filter", "in": "query", "description": "A CQL2 filter expression.", "schema": { "type": "string" } },
              "filterLang": {
                "name": "filter-lang",
                "in": "query",
                "schema": { "type": "string", "enum": [ "cql2-text", "cql2-json" ], "default": "cql2-text" }
              },
              "filterCrs": {
                "name": "filter-crs",
                "in": "query",
                "description": "The CRS of the geometries in the filter, as a URI. CRS84 when absent.",
                "schema": { "type": "string", "format": "uri" }
              }
            },
            "schemas": {
              "searchBody": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "limit": { "type": "integer", "minimum": 1, "default": 10 },
                  "bbox": { "type": "array", "minItems": 4, "maxItems": 6, "items": { "type": "number" } },
                  "datetime": { "type": "string" },
                  "intersects": { "type": "object", "description": "A GeoJSON geometry. It cannot be combined with bbox." },
                  "ids": { "type": "array", "items": { "type": "string" } },
                  "collections": { "type": "array", "items": { "type": "string" } },
                  "fields": {
                    "type": "object",
                    "properties": {
                      "include": { "type": "array", "items": { "type": "string" } },
                      "exclude": { "type": "array", "items": { "type": "string" } }
                    }
                  },
                  "sortby": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "required": [ "field" ],
                      "properties": { "field": { "type": "string" }, "direction": { "type": "string", "enum": [ "asc", "desc" ], "default": "asc" } }
                    }
                  },
                  "filter": {
                    "description": "A CQL2 filter expression: an object in cql2-json, or a string in cql2-text.",
                    "oneOf": [ { "type": "object" }, { "type": "string" } ]
                  },
                  "filter-lang": { "type": "string", "enum": [ "cql2-json", "cql2-text" ] },
                  "filter-crs": { "type": "string", "format": "uri" },
                  "token": { "type": "string", "description": "The page token that a next link carries." }
                }
              },
              "itemCollection": {
                "type": "object",
                "required": [ "type", "features" ],
                "properties": {
                  "type": { "type": "string", "enum": [ "FeatureCollection" ] },
                  "features": { "type": "array", "items": { "type": "object" } },
                  "links": { "type": "array", "items": { "type": "object" } },
                  "numberReturned": { "type": "integer" },
                  "numberMatched": { "type": "integer" }
                }
              },
              "problem": {
                "type": "object",
                "properties": {
                  "type": { "type": "string" },
                  "title": { "type": "string" },
                  "status": { "type": "integer" },
                  "detail": { "type": "string" }
                }
              }
            },
            "responses": {
              "error": {
                "description": "The request could not be answered; the body says why.",
                "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/problem" } } }
              }
            }
          }
        }
        """;
}
