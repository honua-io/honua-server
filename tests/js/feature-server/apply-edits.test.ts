/**
 * Tests for GeoServices REST applyEdits endpoint.
 *
 * Endpoint: POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits
 *
 * Tests cover:
 * - Add operations (new features)
 * - Update operations (modify existing features)
 * - Delete operations (remove features)
 * - Combined operations
 * - Error handling
 */

import { describe, it, expect, beforeAll, afterAll } from 'vitest';
import {
  FeatureServerClient,
  assertEsriFeatureSet as assertFeatureSet,
  assertEditSuccess,
  assertGeoServicesError,
} from '../shared/client';
import { GeometryGenerator } from '../shared/geometry';
import { GEOMETRY_TYPE_CASES } from '../shared/constants';

// =============================================================================
// Test Setup
// =============================================================================

let client: FeatureServerClient;
let geometryGenerator: GeometryGenerator;
const createdObjectIds: number[] = [];

async function addTestFeatures(
  adds: Array<{ geometry?: unknown; attributes: Record<string, unknown> }>,
): Promise<number[]> {
  const response = await client.applyEdits({ adds });
  expect(response.status).toBe(200);
  expect(response.data.addResults).toHaveLength(adds.length);
  const objectIds: number[] = [];
  for (const result of response.data.addResults!) {
    assertEditSuccess(result);
    objectIds.push(result.objectId!);
  }
  return objectIds;
}

beforeAll(() => {
  client = new FeatureServerClient();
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
// Add Operations
// =============================================================================

describe('ApplyEdits - Add Operations', () => {
  describe('Single Feature Add', () => {
    it('should add a single point feature', async () => {
      const point = geometryGenerator.point('add_single_point');

      const response = await client.applyEdits({
        adds: [
          {
            geometry: point.esriJson,
            attributes: { name: 'Test Feature' },
          },
        ],
      });

      expect(response.status).toBe(200);
      expect(response.data.addResults).toBeDefined();
      expect(response.data.addResults?.length).toBe(1);

      const result = response.data.addResults![0];
      assertEditSuccess(result);
      createdObjectIds.push(result.objectId!);
    });

    it('should return objectId for added feature', async () => {
      const point = geometryGenerator.point('add_with_objectid');

      const response = await client.applyEdits({
        adds: [
          {
            geometry: point.esriJson,
            attributes: { name: 'ObjectId Test' },
          },
        ],
      });

      expect(response.status).toBe(200);
      const result = response.data.addResults?.[0];
      expect(result?.objectId).toBeDefined();
      expect(typeof result?.objectId).toBe('number');
      createdObjectIds.push(result!.objectId!);
    });
  });

  describe('Multiple Features Add', () => {
    it('should add multiple features in single request', async () => {
      const adds = [];
      for (let i = 0; i < 3; i++) {
        const point = geometryGenerator.point(`add_multi_${i}`, -122.4 + i * 0.01);
        adds.push({
          geometry: point.esriJson,
          attributes: { name: `Feature ${i}` },
        });
      }

      const response = await client.applyEdits({ adds });

      expect(response.status).toBe(200);
      expect(response.data.addResults?.length).toBe(3);

      for (const result of response.data.addResults!) {
        expect(result.success).toBe(true);
        createdObjectIds.push(result.objectId!);
      }
    });

    it('should add 10 features in batch', async () => {
      const adds = [];
      for (let i = 0; i < 10; i++) {
        const point = geometryGenerator.point(`add_batch_${i}`, -122.4 + i * 0.001);
        adds.push({
          geometry: point.esriJson,
          attributes: { name: `Batch Feature ${i}`, count: i },
        });
      }

      const response = await client.applyEdits({ adds });

      expect(response.status).toBe(200);
      expect(response.data.addResults?.length).toBe(10);

      const successCount = response.data.addResults!.filter((r) => r.success).length;
      expect(successCount).toBe(10);

      for (const result of response.data.addResults!) {
        if (result.objectId) {
          createdObjectIds.push(result.objectId);
        }
      }
    });
  });

  describe('Add Without Geometry', () => {
    it('should handle add without geometry (attributes only)', async () => {
      const response = await client.applyEdits({
        adds: [
          {
            attributes: { name: 'No Geometry Feature' },
          },
        ],
      });

      // May succeed or fail depending on layer configuration
      expect([200, 400]).toContain(response.status);

      if (response.status === 200 && response.data.addResults?.[0]?.objectId) {
        createdObjectIds.push(response.data.addResults[0].objectId);
      }
    });
  });

  describe('Add with Different Geometry Types', () => {
    describe.each(GEOMETRY_TYPE_CASES.slice(0, 5))('geometry: $method', ({ method }) => {
      it(`should add feature with ${method} geometry`, async () => {
        const geom = geometryGenerator.getByMethod(method);

        const response = await client.applyEdits({
          adds: [
            {
              geometry: geom.esriJson,
              attributes: { name: `${method} feature` },
            },
          ],
        });

        expect([200, 400]).toContain(response.status);
        if (response.status === 200) {
          const result = response.data.addResults?.[0];
          expect(result !== undefined || response.data.error !== undefined).toBe(true);
          if (result?.success && result?.objectId) {
            createdObjectIds.push(result.objectId);
          } else if (result) {
            expect(result.success).toBe(false);
          }
        }
      });
    });
  });
});

// =============================================================================
// Update Operations
// =============================================================================

describe('ApplyEdits - Update Operations', () => {
  let testObjectId: number;

  beforeAll(async () => {
    const point = geometryGenerator.point('update_target');
    const [objectId] = await addTestFeatures([
      {
        geometry: point.esriJson,
        attributes: { name: 'Original Name' },
      },
    ]);
    testObjectId = objectId;
    createdObjectIds.push(testObjectId);
  });

  describe('Update Attributes', () => {
    it('should update feature attributes', async () => {
      const response = await client.applyEdits({
        updates: [
          {
            attributes: {
              OBJECTID: testObjectId,
              name: 'Updated Name',
            },
          },
        ],
      });

      expect(response.status).toBe(200);
      expect(response.data.updateResults).toBeDefined();
      expect(response.data.updateResults).toHaveLength(1);
      expect(response.data.updateResults?.[0].success).toBe(true);
    });

    it('should verify updated attributes', async () => {
      const queryResponse = await client.query({
        where: `OBJECTID = ${testObjectId}`,
      });

      const data = assertFeatureSet(queryResponse);
      expect(data.features).toHaveLength(1);
      expect(data.features[0].attributes.name).toBe('Updated Name');
    });
  });

  describe('Update Geometry', () => {
    it('should update feature geometry', async () => {
      const point1 = geometryGenerator.point('geom_update_original', -122.4);
      const [objectId] = await addTestFeatures([
        {
          geometry: point1.esriJson,
          attributes: { name: 'Geometry Update Test' },
        },
      ]);
      createdObjectIds.push(objectId);

      const point2 = geometryGenerator.point('geom_update_new', -122.5);
      const updateResponse = await client.applyEdits({
        updates: [
          {
            geometry: point2.esriJson,
            attributes: { OBJECTID: objectId },
          },
        ],
      });

      expect(updateResponse.status).toBe(200);
      expect(updateResponse.data.updateResults).toHaveLength(1);
      expect(updateResponse.data.updateResults?.[0].success).toBe(true);

      const queryResponse = await client.query({
        where: `OBJECTID = ${objectId}`,
        returnGeometry: true,
      });
      const data = assertFeatureSet(queryResponse);
      expect(data.features).toHaveLength(1);
      const geom = data.features[0].geometry as { x: number; y: number };
      const expected = point2.esriJson as { x: number; y: number };
      expect(geom.x).toBeCloseTo(expected.x, 5);
      expect(geom.y).toBeCloseTo(expected.y, 5);
    });
  });

  describe('Update Nonexistent Feature', () => {
    it('should handle update of nonexistent feature', async () => {
      const response = await client.applyEdits({
        updates: [
          {
            attributes: {
              OBJECTID: 999999999,
              name: 'Should Fail',
            },
          },
        ],
      });

      expect(response.status).toBe(200);
      expect(response.data.updateResults).toHaveLength(1);
      expect(response.data.updateResults?.[0].success).toBe(false);
    });
  });

  describe('Update Multiple Features', () => {
    it('should update multiple features in single request', async () => {
      const adds = [];
      for (let i = 0; i < 3; i++) {
        const point = geometryGenerator.point(`multi_update_${i}`, -122.4 + i * 0.01);
        adds.push({
          geometry: point.esriJson,
          attributes: { name: `Multi Update ${i}` },
        });
      }

      const objectIds = await addTestFeatures(adds);
      createdObjectIds.push(...objectIds);

      const updates = objectIds.map((id, i) => ({
        attributes: {
          OBJECTID: id,
          name: `Updated Multi ${i}`,
        },
      }));

      const updateResponse = await client.applyEdits({ updates });

      expect(updateResponse.status).toBe(200);
      expect(updateResponse.data.updateResults).toHaveLength(3);
      for (const result of updateResponse.data.updateResults!) {
        expect(result.success).toBe(true);
      }

      await assertMultiUpdatePersisted(objectIds);
    });
  });
});

// =============================================================================
// Delete Operations
// =============================================================================

async function assertMultiUpdatePersisted(objectIds: number[]): Promise<void> {
  const queryResponse = await client.query({
    where: `OBJECTID IN (${objectIds.join(',')})`,
  });
  const data = assertFeatureSet(queryResponse);
  expect(data.features).toHaveLength(objectIds.length);
  const nameById = new Map(
    data.features.map((f) => [f.attributes.OBJECTID ?? f.attributes.objectid, f.attributes.name]),
  );
  objectIds.forEach((id, i) => {
    expect(nameById.get(id)).toBe(`Updated Multi ${i}`);
  });
}

describe('ApplyEdits - Delete Operations', () => {
  describe('Delete Single Feature', () => {
    it('should delete a single feature', async () => {
      const point = geometryGenerator.point('delete_single');
      const [objectId] = await addTestFeatures([
        {
          geometry: point.esriJson,
          attributes: { name: 'To Be Deleted' },
        },
      ]);

      const deleteResponse = await client.applyEdits({
        deletes: [objectId],
      });

      expect(deleteResponse.status).toBe(200);
      expect(deleteResponse.data.deleteResults).toBeDefined();
      expect(deleteResponse.data.deleteResults).toHaveLength(1);
      expect(deleteResponse.data.deleteResults?.[0].success).toBe(true);

      const queryResponse = await client.query({
        where: `OBJECTID = ${objectId}`,
      });
      expect(assertFeatureSet(queryResponse).features).toHaveLength(0);
    });
  });

  describe('Delete Multiple Features', () => {
    it('should delete multiple features in single request', async () => {
      const adds = [];
      for (let i = 0; i < 3; i++) {
        const point = geometryGenerator.point(`delete_multi_${i}`, -122.4 + i * 0.01);
        adds.push({
          geometry: point.esriJson,
          attributes: { name: `Delete Me ${i}` },
        });
      }

      const objectIds = await addTestFeatures(adds);

      const deleteResponse = await client.applyEdits({
        deletes: objectIds,
      });

      expect(deleteResponse.status).toBe(200);
      expect(deleteResponse.data.deleteResults).toHaveLength(3);
      for (const result of deleteResponse.data.deleteResults!) {
        expect(result.success).toBe(true);
      }

      const queryResponse = await client.query({
        where: `OBJECTID IN (${objectIds.join(',')})`,
      });
      expect(assertFeatureSet(queryResponse).features).toHaveLength(0);
    });
  });

  describe('Delete Nonexistent Feature', () => {
    it('should handle delete of nonexistent feature gracefully', async () => {
      const response = await client.applyEdits({
        deletes: [999999999],
      });

      expect(response.status).toBe(200);
      expect(response.data.deleteResults).toHaveLength(1);
      expect(response.data.deleteResults?.[0]?.success).toBe(false);
    });
  });
});

// =============================================================================
// Combined Operations
// =============================================================================

describe('ApplyEdits - Combined Operations', () => {
  it('should perform add, update, and delete in single request', async () => {
    const point1 = geometryGenerator.point('combined_update', -122.41);
    const point2 = geometryGenerator.point('combined_delete', -122.42);

    const [updateId, deleteId] = await addTestFeatures([
      { geometry: point1.esriJson, attributes: { name: 'Update Target' } },
      { geometry: point2.esriJson, attributes: { name: 'Delete Target' } },
    ]);
    createdObjectIds.push(updateId);

    const newPoint = geometryGenerator.point('combined_add', -122.43);
    const combinedResponse = await client.applyEdits({
      adds: [
        { geometry: newPoint.esriJson, attributes: { name: 'New Feature' } },
      ],
      updates: [
        { attributes: { OBJECTID: updateId, name: 'Updated' } },
      ],
      deletes: [deleteId],
    });

    expect(combinedResponse.status).toBe(200);
    expect(combinedResponse.data.addResults).toHaveLength(1);
    expect(combinedResponse.data.updateResults).toHaveLength(1);
    expect(combinedResponse.data.deleteResults).toHaveLength(1);

    const addResult = combinedResponse.data.addResults![0];
    assertEditSuccess(addResult);
    const addedId = addResult.objectId!;
    createdObjectIds.push(addedId);
    expect(combinedResponse.data.updateResults![0].success).toBe(true);
    expect(combinedResponse.data.deleteResults![0].success).toBe(true);

    const addedQuery = await client.query({ where: `OBJECTID = ${addedId}` });
    const addedData = assertFeatureSet(addedQuery);
    expect(addedData.features).toHaveLength(1);
    expect(addedData.features[0].attributes.name).toBe('New Feature');

    const updatedQuery = await client.query({ where: `OBJECTID = ${updateId}` });
    const updatedData = assertFeatureSet(updatedQuery);
    expect(updatedData.features).toHaveLength(1);
    expect(updatedData.features[0].attributes.name).toBe('Updated');

    const deletedQuery = await client.query({ where: `OBJECTID = ${deleteId}` });
    expect(assertFeatureSet(deletedQuery).features).toHaveLength(0);
  });

  it('should handle partial failure in combined operations', async () => {
    // Create a feature for valid update
    const point = geometryGenerator.point('partial_fail_update');
    const setupResponse = await client.applyEdits({
      adds: [
        { geometry: point.esriJson, attributes: { name: 'Valid Update' } },
      ],
    });

    expect(setupResponse.status).toBe(200);
    expect(setupResponse.data.addResults?.[0]?.success).toBe(true);
    const validId = setupResponse.data.addResults![0].objectId!;
    createdObjectIds.push(validId);

    // Combined with invalid update
    const response = await client.applyEdits({
      updates: [
        { attributes: { OBJECTID: validId, name: 'Valid Update' } },
        { attributes: { OBJECTID: 999999999, name: 'Invalid Update' } },
      ],
      rollbackOnFailure: false,
    });

    expect(response.status).toBe(200);

    // First should succeed, second should fail
    const results = response.data.updateResults || [];
    expect(results).toHaveLength(2);
    expect(results[0].success).toBe(true);
    expect(results[1].success).toBe(false);
  });
});

// =============================================================================
// Error Handling
// =============================================================================

describe('ApplyEdits - Error Handling', () => {
  describe('Invalid JSON', () => {
    it('should return 400 for invalid adds JSON', async () => {
      // This tests the raw POST with invalid data
      const url = `${process.env.HONUA_BASE_URL || 'http://localhost:5555'}/rest/services/${process.env.HONUA_SERVICE_ID || 'test_service_gw0'}/FeatureServer/${process.env.HONUA_LAYER_ID || '1000'}/applyEdits`;

      const response = await fetch(url, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/x-www-form-urlencoded',
          ...(process.env.HONUA_API_KEY ? { 'X-API-Key': process.env.HONUA_API_KEY } : {}),
        },
        body: new URLSearchParams({ adds: 'not valid json', f: 'json' }),
      });

      const body = (await response.json()) as unknown;
      assertGeoServicesError({ status: response.status, data: body }, { bodyCodes: [400] });
    });
  });

  describe('Invalid Layer', () => {
    it('should return error for nonexistent layer', async () => {
      const point = geometryGenerator.point('invalid_layer');

      const response = await client.applyEdits(
        {
          adds: [
            { geometry: point.esriJson, attributes: { name: 'Test' } },
          ],
        },
        99999,
      );

      assertGeoServicesError(response, { bodyCodes: [400, 404] });
    });
  });

  describe('Empty Request', () => {
    it('should handle empty applyEdits request', async () => {
      const response = await client.applyEdits({});
      expect([200, 400]).toContain(response.status);
    });
  });

  describe('Invalid Geometry', () => {
    it('should handle malformed geometry', async () => {
      const response = await client.applyEdits({
        adds: [
          {
            geometry: { invalid: 'geometry' } as any,
            attributes: { name: 'Invalid Geom' },
          },
        ],
      });

      expect([200, 400]).toContain(response.status);
      if (response.status === 200) {
        const failedAdd = response.data.addResults?.[0]?.success === false;
        expect(failedAdd || response.data.error !== undefined).toBe(true);
      }
    });
  });
});

// =============================================================================
// Edge Cases
// =============================================================================

describe('ApplyEdits - Edge Cases', () => {
  it('should handle empty adds array', async () => {
    const response = await client.applyEdits({ adds: [] });
    expect(response.status).toBe(200);
    expect(response.data.addResults?.length ?? 0).toBe(0);
  });

  it('should handle empty updates array', async () => {
    const response = await client.applyEdits({ updates: [] });
    expect(response.status).toBe(200);
    expect(response.data.updateResults?.length ?? 0).toBe(0);
  });

  it('should handle empty deletes array', async () => {
    const response = await client.applyEdits({ deletes: [] });
    expect(response.status).toBe(200);
    expect(response.data.deleteResults?.length ?? 0).toBe(0);
  });

  it('should handle feature with many attributes', async () => {
    const point = geometryGenerator.point('many_attrs');
    const attributes: Record<string, unknown> = { name: 'Many Attributes' };

    // Add many numeric attributes
    for (let i = 0; i < 20; i++) {
      attributes[`field_${i}`] = i;
    }

    const response = await client.applyEdits({
      adds: [
        { geometry: point.esriJson, attributes },
      ],
    });

    expect([200, 400]).toContain(response.status);
    if (response.status === 200) {
      const result = response.data.addResults?.[0];
      expect(result !== undefined || response.data.error !== undefined).toBe(true);
      if (result?.objectId) {
        createdObjectIds.push(result.objectId);
      }
    }
  });

  it('should handle special characters in attribute values', async () => {
    const point = geometryGenerator.point('special_chars');

    const response = await client.applyEdits({
      adds: [
        {
          geometry: point.esriJson,
          attributes: {
            name: "Test's \"quoted\" value",
            description: 'Line1\nLine2\tTab',
          },
        },
      ],
    });

    expect(response.status).toBe(200);
    const result = response.data.addResults?.[0];
    expect(result?.success).toBe(true);
    expect(result?.objectId).toBeDefined();
    createdObjectIds.push(result!.objectId!);
  });
});
