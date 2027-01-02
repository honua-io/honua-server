/**
 * Tests for comprehensive geometry type coverage in FeatureServer.
 *
 * Tests all GeoJSON geometry types:
 * - Points, MultiPoints
 * - LineStrings, MultiLineStrings
 * - Polygons with holes, MultiPolygons with holes
 * - GeometryCollections
 * - Null geometries
 *
 * Each geometry type is tested for:
 * - Add via applyEdits
 * - Query roundtrip validation
 * - Geometry validity
 */

import { describe, it, expect, beforeAll, afterAll } from 'vitest';
import { FeatureServerClient, assertFeatureSet, assertGeoJsonFeatureCollection } from '../shared/client';
import { GeometryGenerator, TestGeometry } from '../shared/geometry';
import { ALL_GEOMETRY_METHODS, GEOMETRY_TYPE_CASES } from '../shared/constants';

// =============================================================================
// Test Setup
// =============================================================================

let client: FeatureServerClient;
let geometryGenerator: GeometryGenerator;
const createdObjectIds: number[] = [];

beforeAll(() => {
  // This suite adds point/line/polygon features to a single layer, which requires a 'Mixed'
  // (unconstrained) layer under the edit-time geometry-type enforcement. In CI the shared layer 0 is a
  // Point layer (esri-leaflet's FeatureLayer needs a concrete geometryType), so target the dedicated
  // Mixed layer via HONUA_MIXED_LAYER_ID; locally the provisioned default layer is already Mixed.
  const mixedLayerId = process.env.HONUA_MIXED_LAYER_ID;
  client = new FeatureServerClient(mixedLayerId ? { layerId: Number.parseInt(mixedLayerId, 10) } : {});
  geometryGenerator = new GeometryGenerator();
});

afterAll(async () => {
  // Cleanup created features
  if (createdObjectIds.length > 0) {
    await client.deleteFeatures(createdObjectIds).catch(() => {
      // Ignore cleanup errors
    });
  }
});

// =============================================================================
// Geometry Roundtrip Helper
// =============================================================================

const COORDINATE_TOLERANCE = 1e-6;

function expectPositionClose(actual: number[], expected: number[]): void {
  expect(actual.length).toBeGreaterThanOrEqual(2);
  expect(actual[0]).toBeCloseTo(expected[0], 6);
  expect(actual[1]).toBeCloseTo(expected[1], 6);
}

function positionMatches(a: number[], b: number[]): boolean {
  return (
    a.length >= 2 &&
    b.length >= 2 &&
    Math.abs(a[0] - b[0]) <= COORDINATE_TOLERANCE &&
    Math.abs(a[1] - b[1]) <= COORDINATE_TOLERANCE
  );
}

function expectRingClose(actual: number[][], expected: number[][]): void {
  expect(actual).toHaveLength(expected.length);
  if (expected.length === 0) return;

  expect(positionMatches(actual[0], actual[actual.length - 1]), 'Ring must be closed').toBe(true);
  const actualOpen = actual.slice(0, -1);
  const expectedOpen = expected.slice(0, -1);
  const matchesFrom = (candidate: number[][], start: number): boolean =>
    candidate.every((pos, idx) => positionMatches(pos, expectedOpen[(start + idx) % expectedOpen.length]));

  const reversed = [...actualOpen].reverse();
  const matched =
    actualOpen.some((_, start) => matchesFrom(actualOpen, start)) ||
    reversed.some((_, start) => matchesFrom(reversed, start));
  expect(matched, 'Ring coordinates did not match expected ring').toBe(true);
}

function expectLineClose(actual: number[][], expected: number[][]): void {
  expect(actual).toHaveLength(expected.length);
  actual.forEach((pos, idx) => expectPositionClose(pos, expected[idx]));
}

function expectPolygonRingsClose(actualRings: number[][][], expectedRings: number[][][]): void {
  expect(actualRings).toHaveLength(expectedRings.length);
  actualRings.forEach((ring, idx) => expectRingClose(ring, expectedRings[idx]));
}

function expectPolygonsMatch(actual: Record<string, any>, expected: Record<string, any>): void {
  const isMulti = expected.type === 'MultiPolygon';
  const allowedTypes = isMulti
    ? ['MultiPolygon', ...(expected.coordinates.length === 1 ? ['Polygon'] : [])]
    : ['Polygon', 'MultiPolygon'];
  expect(allowedTypes).toContain(actual.type);
  const actualPolygons: number[][][][] =
    actual.type === 'Polygon' ? [actual.coordinates] : actual.coordinates;
  const expectedPolygons: number[][][][] =
    isMulti ? expected.coordinates : [expected.coordinates];
  expect(actualPolygons).toHaveLength(expectedPolygons.length);
  actualPolygons.forEach((actualRings, idx) => expectPolygonRingsClose(actualRings, expectedPolygons[idx]));
}

function expectGeometryMatches(actual: Record<string, any>, expected: Record<string, any>): void {
  const actualType = actual.type as string;
  const expectedType = expected.type as string;

  if (expectedType === 'Point') {
    expect(actualType).toBe('Point');
    expectPositionClose(actual.coordinates, expected.coordinates);
    return;
  }
  if (expectedType === 'MultiPoint') {
    const allowedTypes = ['MultiPoint', ...(expected.coordinates.length === 1 ? ['Point'] : [])];
    expect(allowedTypes).toContain(actualType);
    const actualPoints = actualType === 'Point' ? [actual.coordinates] : actual.coordinates;
    expect(actualPoints).toHaveLength(expected.coordinates.length);
    actualPoints.forEach((pos: number[], idx: number) => expectPositionClose(pos, expected.coordinates[idx]));
    return;
  }
  if (expectedType === 'LineString' || expectedType === 'MultiLineString') {
    const isMulti = expectedType === 'MultiLineString';
    const allowedTypes = isMulti
      ? ['MultiLineString', ...(expected.coordinates.length === 1 ? ['LineString'] : [])]
      : ['LineString', 'MultiLineString'];
    expect(allowedTypes).toContain(actualType);
    const actualLines = actualType === 'LineString' ? [actual.coordinates] : actual.coordinates;
    const expectedLines = isMulti ? expected.coordinates : [expected.coordinates];
    expect(actualLines).toHaveLength(expectedLines.length);
    actualLines.forEach((line: number[][], idx: number) => expectLineClose(line, expectedLines[idx]));
    return;
  }
  if (expectedType === 'Polygon' || expectedType === 'MultiPolygon') {
    expectPolygonsMatch(actual, expected);
    return;
  }
  throw new Error(`Unsupported expected geometry type in roundtrip verification: ${expectedType}`);
}

async function verifyGeometryRoundtrip(testGeom: TestGeometry): Promise<void> {
  expect(testGeom.geojson).not.toBeNull();
  expect(testGeom.esriJson).not.toBeNull();

  const addResponse = await client.applyEdits({
    adds: [
      {
        geometry: testGeom.esriJson,
        attributes: { name: testGeom.name },
      },
    ],
  });

  expect(addResponse.status).toBe(200);
  const addResult = addResponse.data.addResults?.[0];
  expect(addResult?.success).toBe(true);
  expect(addResult?.objectId).toBeDefined();

  const objectId = addResult!.objectId!;
  createdObjectIds.push(objectId);

  const queryResponse = await client.queryGeoJson({
    where: `OBJECTID = ${objectId}`,
    returnGeometry: true,
  });

  expect(queryResponse.status).toBe(200);
  const data = assertGeoJsonFeatureCollection(queryResponse);

  expect(data.features).toHaveLength(1);
  expect(data.features[0].geometry).toBeTruthy();
  const retrievedGeom = data.features[0].geometry! as Record<string, any>;
  expectGeometryMatches(retrievedGeom, testGeom.geojson! as Record<string, any>);
}

// =============================================================================
// Individual Geometry Type Tests
// =============================================================================

function assertGeometryCollectionAddRejected(addResponse: {
  status: number;
  data: { addResults?: Array<{ success?: boolean }>; error?: unknown };
}): void {
  expect([200, 400]).toContain(addResponse.status);
  if (addResponse.status === 200) {
    const result = addResponse.data.addResults?.[0];
    expect(result?.success === false || addResponse.data.error !== undefined).toBe(true);
  }
}

async function verifyGeometryCollectionRejected(): Promise<void> {
  const geomColl = geometryGenerator.geometryCollection('geocollection_roundtrip');
  expect(geomColl.geojson?.type).toBe('GeometryCollection');
  expect(geomColl.esriJson).toBeNull();
  const addResponse = await client.applyEdits({
    adds: [{ geometry: geomColl.geojson, attributes: { name: geomColl.name } }],
  });
  assertGeometryCollectionAddRejected(addResponse);
}

describe('Geometry Types - Individual Tests', () => {
  describe('Point Geometry', () => {
    it('should add and retrieve a Point geometry', async () => {
      const point = geometryGenerator.point('point_roundtrip');
      await verifyGeometryRoundtrip(point);
    });

    it('should handle point at origin', async () => {
      const point = geometryGenerator.point('point_origin', 0, 0);
      await verifyGeometryRoundtrip(point);
    });

    it('should handle point at max coordinates', async () => {
      const point = geometryGenerator.point('point_max', 180, 90);
      await verifyGeometryRoundtrip(point);
    });

    it('should handle point at min coordinates', async () => {
      const point = geometryGenerator.point('point_min', -180, -90);
      await verifyGeometryRoundtrip(point);
    });
  });

  describe('MultiPoint Geometry', () => {
    it('should add and retrieve a MultiPoint geometry', async () => {
      const multipoint = geometryGenerator.multipoint('multipoint_roundtrip');
      await verifyGeometryRoundtrip(multipoint);
    });

    it('should handle MultiPoint with single point', async () => {
      const multipoint = geometryGenerator.multipoint('multipoint_single', 1);
      await verifyGeometryRoundtrip(multipoint);
    });

    it('should handle MultiPoint with many points', async () => {
      const multipoint = geometryGenerator.multipoint('multipoint_many', 10);
      await verifyGeometryRoundtrip(multipoint);
    });
  });

  describe('LineString Geometry', () => {
    it('should add and retrieve a LineString geometry', async () => {
      const linestring = geometryGenerator.linestring('linestring_roundtrip');
      await verifyGeometryRoundtrip(linestring);
    });

    it('should handle LineString with minimum points', async () => {
      const linestring = geometryGenerator.linestring('linestring_min', 2);
      await verifyGeometryRoundtrip(linestring);
    });

    it('should handle LineString with many points', async () => {
      const linestring = geometryGenerator.linestring('linestring_many', 20);
      await verifyGeometryRoundtrip(linestring);
    });
  });

  describe('MultiLineString Geometry', () => {
    it('should add and retrieve a MultiLineString geometry', async () => {
      const multiline = geometryGenerator.multilinestring('multilinestring_roundtrip');
      await verifyGeometryRoundtrip(multiline);
    });

    it('should handle MultiLineString with single line', async () => {
      const multiline = geometryGenerator.multilinestring('multilinestring_single', 1);
      await verifyGeometryRoundtrip(multiline);
    });

    it('should handle MultiLineString with many lines', async () => {
      const multiline = geometryGenerator.multilinestring('multilinestring_many', 5);
      await verifyGeometryRoundtrip(multiline);
    });
  });

  describe('Polygon Geometry', () => {
    it('should add and retrieve a simple Polygon', async () => {
      const polygon = geometryGenerator.polygonSimple('polygon_simple_roundtrip');
      await verifyGeometryRoundtrip(polygon);
    });

    it('should add and retrieve a Polygon with one hole', async () => {
      const polygon = geometryGenerator.polygonWithHole('polygon_hole_roundtrip');
      await verifyGeometryRoundtrip(polygon);
    });

    it('should add and retrieve a Polygon with multiple holes', async () => {
      const polygon = geometryGenerator.polygonWithMultipleHoles('polygon_multiholes_roundtrip');
      await verifyGeometryRoundtrip(polygon);
    });
  });

  describe('MultiPolygon Geometry', () => {
    it('should add and retrieve a simple MultiPolygon', async () => {
      const multipoly = geometryGenerator.multipolygonSimple('multipolygon_simple_roundtrip');
      await verifyGeometryRoundtrip(multipoly);
    });

    it('should add and retrieve a MultiPolygon with holes', async () => {
      const multipoly = geometryGenerator.multipolygonWithHoles('multipolygon_holes_roundtrip');
      await verifyGeometryRoundtrip(multipoly);
    });
  });

  describe('GeometryCollection', () => {
    it('should not downgrade GeometryCollection and should reject it on FeatureServer applyEdits', async () => {
      await verifyGeometryCollectionRejected();
    });
  });

  describe('Null Geometry', () => {
    it('should add a feature with null geometry', async () => {
      const addResponse = await client.applyEdits({
        adds: [
          {
            geometry: null,
            attributes: { name: 'Null Geometry Test' },
          },
        ],
      });

      expect(addResponse.status).toBe(200);
      const addResult = addResponse.data.addResults?.[0];
      expect(addResult).toBeDefined();
      if (addResult?.success) {
        expect(addResult.objectId).toBeDefined();
        createdObjectIds.push(addResult.objectId!);

        // Query back
        const queryResponse = await client.query({
          where: `OBJECTID = ${addResult.objectId}`,
          returnGeometry: true,
        });

        expect(queryResponse.status).toBe(200);
        const data = assertFeatureSet(queryResponse);
        expect(data.features).toHaveLength(1);
        expect(data.features[0].geometry).toBeNull();
      } else {
        expect(addResult?.error ?? addResponse.data.error).toBeDefined();
      }
    });
  });
});

// =============================================================================
// Geometry Type Matrix Tests
// =============================================================================

describe('Geometry Type Matrix - Query Coverage', () => {
  describe.each(GEOMETRY_TYPE_CASES)(
    'Query with $method geometry',
    ({ method, esriType }) => {
      it('should accept geometry as query filter', async () => {
        const geom = geometryGenerator.getByMethod(method);

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(geom.esriJson),
          geometryType: esriType,
          spatialRel: 'esriSpatialRelIntersects',
        });

        expect(response.status).toBe(200);
        assertFeatureSet(response);
      });

      it('should return features in Esri JSON format', async () => {
        const geom = geometryGenerator.getByMethod(method);

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(geom.esriJson),
          geometryType: esriType,
          spatialRel: 'esriSpatialRelIntersects',
          returnGeometry: true,
          f: 'json',
        });

        expect(response.status).toBe(200);
        const data = assertFeatureSet(response);

        // Validate GSR geometry structure if features returned
        for (const feature of data.features) {
          if (feature.geometry) {
            const geomData = feature.geometry as Record<string, unknown>;
            const hasPoint = 'x' in geomData && 'y' in geomData;
            const hasRings = 'rings' in geomData;
            const hasPaths = 'paths' in geomData;
            const hasPoints = 'points' in geomData;
            expect(hasPoint || hasRings || hasPaths || hasPoints).toBe(true);
          }
        }
      });

      it('should return features in GeoJSON format', async () => {
        const geom = geometryGenerator.getByMethod(method);

        const response = await client.queryGeoJson({
          where: '1=1',
          geometry: JSON.stringify(geom.esriJson),
          geometryType: esriType,
          spatialRel: 'esriSpatialRelIntersects',
          returnGeometry: true,
        });

        expect(response.status).toBe(200);
        const data = assertGeoJsonFeatureCollection(response);

        // Validate GeoJSON structure
        for (const feature of data.features) {
          expect(feature.type).toBe('Feature');
          expect(feature).toHaveProperty('properties');
          if (feature.geometry) {
            expect(feature.geometry.type).toBeDefined();
          }
        }
      });
    },
  );
});

// =============================================================================
// All Geometry Methods Matrix
// =============================================================================

describe('All Geometry Methods - Roundtrip Matrix', () => {
  describe.each(ALL_GEOMETRY_METHODS)('geometry method: %s', (method) => {
    it('should support add operation', async () => {
      // Skip null geometry as it's handled separately
      if (method === 'nullGeometry') {
        return;
      }

      const geom = geometryGenerator.getByMethod(method);
      const geomWithUniqueName = {
        ...geom,
        name: `${method}_matrix_${Date.now()}`,
      };

      const addResponse = await client.applyEdits({
        adds: [
          {
            geometry: method === 'geometryCollection' ? geomWithUniqueName.geojson : geomWithUniqueName.esriJson,
            attributes: { name: geomWithUniqueName.name },
          },
        ],
      });

      if (method === 'geometryCollection') {
        assertGeometryCollectionAddRejected(addResponse);
        return;
      }

      expect(addResponse.status).toBe(200);
      const addResult = addResponse.data.addResults?.[0];
      expect(addResult?.success).toBe(true);
      expect(addResult?.objectId).toBeDefined();
      createdObjectIds.push(addResult!.objectId!);
    });
  });
});

// =============================================================================
// Geometry Validity Tests
// =============================================================================

describe('Geometry Validity', () => {
  it('should return valid geometries when queried', async () => {
    const response = await client.queryGeoJson({
      where: '1=1',
      returnGeometry: true,
      resultRecordCount: 50,
    });

    expect(response.status).toBe(200);
    const data = assertGeoJsonFeatureCollection(response);

    for (const feature of data.features) {
      if (feature.geometry) {
        // Basic validity checks
        expect(feature.geometry.type).toBeDefined();

        switch (feature.geometry.type) {
          case 'Point':
            expect(feature.geometry.coordinates).toBeInstanceOf(Array);
            expect(feature.geometry.coordinates.length).toBeGreaterThanOrEqual(2);
            break;
          case 'LineString':
            expect(feature.geometry.coordinates).toBeInstanceOf(Array);
            expect(feature.geometry.coordinates.length).toBeGreaterThanOrEqual(2);
            break;
          case 'Polygon':
            expect(feature.geometry.coordinates).toBeInstanceOf(Array);
            expect(feature.geometry.coordinates.length).toBeGreaterThanOrEqual(1);
            // Exterior ring should have at least 4 points (closed)
            expect(feature.geometry.coordinates[0].length).toBeGreaterThanOrEqual(4);
            break;
          default:
            break;
        }
      }
    }
  });

  it('should return valid Esri geometries', async () => {
    const response = await client.query({
      where: '1=1',
      returnGeometry: true,
      resultRecordCount: 50,
      f: 'json',
    });

    expect(response.status).toBe(200);
    const data = assertFeatureSet(response);

    for (const feature of data.features) {
      if (feature.geometry) {
        const geom = feature.geometry as Record<string, unknown>;

        // Check for valid GSR geometry structure
        const hasPoint = 'x' in geom && 'y' in geom;
        const hasMultiPoint = 'points' in geom && Array.isArray(geom.points);
        const hasPolyline = 'paths' in geom && Array.isArray(geom.paths);
        const hasPolygon = 'rings' in geom && Array.isArray(geom.rings);

        expect(hasPoint || hasMultiPoint || hasPolyline || hasPolygon).toBe(true);

        // Validate coordinates
        if (hasPoint) {
          expect(typeof geom.x).toBe('number');
          expect(typeof geom.y).toBe('number');
        }
        if (hasMultiPoint) {
          expect((geom.points as any[]).length).toBeGreaterThan(0);
        }
        if (hasPolyline) {
          expect((geom.paths as any[]).length).toBeGreaterThan(0);
        }
        if (hasPolygon) {
          expect((geom.rings as any[]).length).toBeGreaterThan(0);
        }
      }
    }
  });
});
