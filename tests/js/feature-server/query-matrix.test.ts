/**
 * Matrix coverage for FeatureServer query parameters.
 *
 * Tests all combinations of:
 * - Spatial relationships (9 non-distance + 2 distance × 4 units = 17 variations)
 * - Geometry types (9 variations)
 * - Input/Output spatial references
 * - Nearest count queries
 */

import { describe, it, expect, beforeAll } from 'vitest';
import {
  FeatureServerClient,
  assertEsriFeatureSet,
  assertGeoJsonFeatureCollection,
  assertGeoServicesError,
} from '../shared/client';
import { GeometryGenerator } from '../shared/geometry';
import {
  NON_DISTANCE_SPATIAL_RELS,
  DISTANCE_SPATIAL_RELS,
  DISTANCE_UNITS,
  GEOMETRY_TYPE_CASES,
} from '../shared/constants';

// =============================================================================
// Test Setup
// =============================================================================

let client: FeatureServerClient;
let geometryGenerator: GeometryGenerator;

beforeAll(() => {
  client = new FeatureServerClient();
  geometryGenerator = new GeometryGenerator();
});

// =============================================================================
// Spatial Relationship Matrix Tests
// =============================================================================

describe('Spatial Relationship Matrix', () => {
  describe('Non-Distance Spatial Relationships', () => {
    describe.each(NON_DISTANCE_SPATIAL_RELS)('spatialRel: %s', (spatialRel) => {
      it('should return 200 with envelope geometry', async () => {
        const envelope = geometryGenerator.envelope();

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(envelope),
          geometryType: 'esriGeometryEnvelope',
          spatialRel,
        });

        expect(response.status).toBe(200);
        const data = assertEsriFeatureSet(response);
        expect(data.features).toBeDefined();
      });

      it('should return 200 with point geometry', async () => {
        const point = geometryGenerator.point();

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(point.esriJson),
          geometryType: 'esriGeometryPoint',
          spatialRel,
        });

        assertEsriFeatureSet(response);
      });

      it('should return 200 with polygon geometry', async () => {
        const polygon = geometryGenerator.polygonSimple();

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(polygon.esriJson),
          geometryType: 'esriGeometryPolygon',
          spatialRel,
        });

        assertEsriFeatureSet(response);
      });
    });
  });

  describe('Distance-Based Spatial Relationships', () => {
    describe.each(DISTANCE_SPATIAL_RELS)('spatialRel: %s', (spatialRel) => {
      describe.each(DISTANCE_UNITS)('unit: %s', (unit) => {
        it('should return 200 with point geometry and distance', async () => {
          const point = geometryGenerator.point();

          const response = await client.query({
            where: '1=1',
            geometry: JSON.stringify(point.esriJson),
            geometryType: 'esriGeometryPoint',
            spatialRel,
            distance: 1000,
            units: unit,
          });

          assertEsriFeatureSet(response);
        });

        it('should return 200 with envelope geometry and distance', async () => {
          const envelope = geometryGenerator.envelope();

          const response = await client.query({
            where: '1=1',
            geometry: JSON.stringify(envelope),
            geometryType: 'esriGeometryEnvelope',
            spatialRel,
            distance: 500,
            units: unit,
          });

          assertEsriFeatureSet(response);
        });
      });
    });

    it('should return 400 when distance parameter is missing for withinDistance', async () => {
      const point = geometryGenerator.point();

      const response = await client.query({
        where: '1=1',
        geometry: JSON.stringify(point.esriJson),
        geometryType: 'esriGeometryPoint',
        spatialRel: 'withinDistance',
        // No distance parameter
      });

      assertGeoServicesError(response, { bodyCodes: [400] });
    });

    it('should return 400 when distance parameter is missing for beyondDistance', async () => {
      const point = geometryGenerator.point();

      const response = await client.query({
        where: '1=1',
        geometry: JSON.stringify(point.esriJson),
        geometryType: 'esriGeometryPoint',
        spatialRel: 'beyondDistance',
        // No distance parameter
      });

      assertGeoServicesError(response, { bodyCodes: [400] });
    });
  });
});

// =============================================================================
// Geometry Type Matrix Tests
// =============================================================================

describe('Geometry Type Matrix', () => {
  describe.each(GEOMETRY_TYPE_CASES)(
    'geometry: $method -> $esriType',
    ({ method, esriType }) => {
      it('should return 200 when used as query geometry', async () => {
        const geom = geometryGenerator.getByMethod(method);

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(geom.esriJson),
          geometryType: esriType,
          spatialRel: 'esriSpatialRelIntersects',
        });

        expect(response.status).toBe(200);
        assertEsriFeatureSet(response);
      });

      it('should return 200 with esriSpatialRelContains', async () => {
        const geom = geometryGenerator.getByMethod(method);

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(geom.esriJson),
          geometryType: esriType,
          spatialRel: 'esriSpatialRelContains',
        });

        assertEsriFeatureSet(response);
      });

      it('should return 200 with esriSpatialRelWithin', async () => {
        const geom = geometryGenerator.getByMethod(method);

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(geom.esriJson),
          geometryType: esriType,
          spatialRel: 'esriSpatialRelWithin',
        });

        assertEsriFeatureSet(response);
      });
    },
  );
});

// =============================================================================
// Input/Output Spatial Reference Matrix
// =============================================================================

function expectOutputSpatialReference(
  data: { spatialReference?: { wkid: number; latestWkid?: number }; features: Array<{ geometry?: Record<string, unknown> | null }> },
  expectedWkid: 4326 | 3857,
): void {
  expect(data.spatialReference).toBeDefined();
  expect(
    data.spatialReference!.wkid === expectedWkid || data.spatialReference!.latestWkid === expectedWkid,
  ).toBe(true);
  const maxX = expectedWkid === 4326 ? 180 : 20037509;
  const maxY = expectedWkid === 4326 ? 90 : 20048967;
  for (const feature of data.features) {
    const geom = feature.geometry as { x?: number; y?: number } | null | undefined;
    if (geom && typeof geom.x === 'number' && typeof geom.y === 'number') {
      expect(Math.abs(geom.x)).toBeLessThanOrEqual(maxX);
      expect(Math.abs(geom.y)).toBeLessThanOrEqual(maxY);
    }
  }
}

describe('Spatial Reference Matrix', () => {
  describe('Input Spatial Reference (inSR)', () => {
    it('should accept inSR=4326 (WGS84)', async () => {
      const point = geometryGenerator.point();

      const response = await client.query({
        where: '1=1',
        geometry: JSON.stringify(point.esriJson),
        geometryType: 'esriGeometryPoint',
        inSR: '4326',
      });

      assertEsriFeatureSet(response);
    });

    it('should accept inSR=3857 (Web Mercator) with transformed coordinates', async () => {
      const webMercatorPoint = {
        x: -13627665.27,
        y: 4548084.22,
        spatialReference: { wkid: 3857 },
      };

      const response = await client.query({
        where: '1=1',
        geometry: JSON.stringify(webMercatorPoint),
        geometryType: 'esriGeometryPoint',
        inSR: '3857',
      });

      assertEsriFeatureSet(response);
    });

    it('should return 400 for invalid inSR', async () => {
      const response = await client.query({
        where: '1=1',
        inSR: 'invalid',
      });

      assertGeoServicesError(response, { bodyCodes: [400] });
    });
  });

  describe('Output Spatial Reference (outSR)', () => {
    it('should return geometry in WGS84 when outSR=4326', async () => {
      const response = await client.query({
        where: '1=1',
        returnGeometry: true,
        outSR: '4326',
      });

      const data = assertEsriFeatureSet(response);
      expectOutputSpatialReference(data, 4326);
    });

    it('should return geometry in Web Mercator when outSR=3857', async () => {
      const response = await client.query({
        where: '1=1',
        returnGeometry: true,
        outSR: '3857',
      });

      const data = assertEsriFeatureSet(response);
      expectOutputSpatialReference(data, 3857);
    });

    it('should return 400 for invalid outSR', async () => {
      const response = await client.query({
        where: '1=1',
        outSR: 'invalid',
      });

      assertGeoServicesError(response, { bodyCodes: [400] });
    });
  });

  describe('Combined inSR and outSR', () => {
    it('should transform from 4326 to 3857', async () => {
      const point = geometryGenerator.point();

      const response = await client.query({
        where: '1=1',
        geometry: JSON.stringify(point.esriJson),
        geometryType: 'esriGeometryPoint',
        inSR: '4326',
        outSR: '3857',
        returnGeometry: true,
      });

      const data = assertEsriFeatureSet(response);
      expectOutputSpatialReference(data, 3857);
    });

    it('should transform from 3857 to 4326', async () => {
      const webMercatorPoint = {
        x: -13627665.27,
        y: 4548084.22,
        spatialReference: { wkid: 3857 },
      };

      const response = await client.query({
        where: '1=1',
        geometry: JSON.stringify(webMercatorPoint),
        geometryType: 'esriGeometryPoint',
        inSR: '3857',
        outSR: '4326',
        returnGeometry: true,
      });

      const data = assertEsriFeatureSet(response);
      expectOutputSpatialReference(data, 4326);
    });
  });
});

// =============================================================================
// Nearest Count Matrix
// =============================================================================

describe('Nearest Count Matrix', () => {
  it('should return 400 when nearestCount used without geometry', async () => {
    const response = await client.query({
      where: '1=1',
      nearestCount: 3,
    } as any);

    assertGeoServicesError(response, { bodyCodes: [400] });
  });

  it('should return features with distance when returnDistance=true', async () => {
    const point = geometryGenerator.point();

    const response = await client.query({
      where: '1=1',
      geometry: JSON.stringify(point.esriJson),
      geometryType: 'esriGeometryPoint',
      nearestCount: 3,
      returnDistance: true,
    } as any);

    const data = assertEsriFeatureSet(response);
    expect(data.features.length).toBeGreaterThan(0);
    expect(data.features[0].attributes).toHaveProperty('distance');
    expect(typeof data.features[0].attributes.distance).toBe('number');
    expect(Number.isFinite(data.features[0].attributes.distance)).toBe(true);
  });

  describe.each([1, 3, 5, 10])('nearestCount: %d', (count) => {
    it(`should return at most ${count} features`, async () => {
      const point = geometryGenerator.point();

      const response = await client.query({
        where: '1=1',
        geometry: JSON.stringify(point.esriJson),
        geometryType: 'esriGeometryPoint',
        nearestCount: count,
      } as any);

      const data = assertEsriFeatureSet(response);
      expect(data.features.length).toBeGreaterThan(0);
      expect(data.features.length).toBeLessThanOrEqual(count);
    });
  });
});

// =============================================================================
// Combined Spatial + Attribute Filter Matrix
// =============================================================================

describe('Combined Spatial + Attribute Filters', () => {
  const spatialRels = ['esriSpatialRelIntersects', 'esriSpatialRelContains'];
  const whereConditions = [
    { name: 'simple equality', where: "name = 'test'" },
    { name: 'comparison', where: 'count > 0' },
    { name: 'compound AND', where: "name = 'test' AND count > 0" },
    { name: 'compound OR', where: "name = 'a' OR name = 'b'" },
  ];

  describe.each(spatialRels)('spatialRel: %s', (spatialRel) => {
    describe.each(whereConditions)('WHERE: $name', ({ where }) => {
      it('should combine spatial and attribute filters', async () => {
        const envelope = geometryGenerator.envelope();

        const response = await client.query({
          where,
          geometry: JSON.stringify(envelope),
          geometryType: 'esriGeometryEnvelope',
          spatialRel,
        });

        expect(response.status).toBe(200);
        assertEsriFeatureSet(response);
      });
    });
  });
});

// =============================================================================
// Response Format Matrix
// =============================================================================

describe('Response Format Matrix', () => {
  describe.each(['json', 'geojson'] as const)('format: %s', (format) => {
    describe.each(NON_DISTANCE_SPATIAL_RELS.slice(0, 3))('spatialRel: %s', (spatialRel) => {
      it(`should return ${format} format with spatial filter`, async () => {
        const envelope = geometryGenerator.envelope();

        const response = await client.query({
          where: '1=1',
          geometry: JSON.stringify(envelope),
          geometryType: 'esriGeometryEnvelope',
          spatialRel,
          f: format,
        });

        if (format === 'json') {
          const data = assertEsriFeatureSet(response);
          if (data.features.length > 0) {
            expect(data.features[0]).toHaveProperty('attributes');
          }
        } else {
          const data = assertGeoJsonFeatureCollection(response);
          if (data.features.length > 0) {
            expect(data.features[0]).toHaveProperty('properties');
          }
        }
      });
    });
  });
});
