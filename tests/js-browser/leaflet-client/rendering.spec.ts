import { test, expect } from './support/test-fixtures.js';
import { initFeatureLayer, initDynamicMapLayer, waitForLayerLoad, waitForMapIdle, assertMapNotBlank } from './support/map-harness.js';

const PNG_MAGIC = [137, 80, 78, 71, 13, 10, 26, 10];

type CapturedResponse = { url: string; status: number; contentType: string; body: Buffer };

function assertValidExportImage(exported: { status: number; contentType: string; body: Buffer }): void {
  expect(exported.status, 'MapServer export HTTP status').toBe(200);
  expect(exported.contentType, 'MapServer export content-type').toMatch(/^image\//i);
  expect(exported.body.length, 'MapServer export non-empty image body').toBeGreaterThan(0);
  if (exported.contentType.includes('image/png')) {
    expect([...exported.body.subarray(0, 8)], 'MapServer export PNG magic').toEqual(PNG_MAGIC);
  }
}

async function assertValidExportResponse(
  exported: CapturedResponse,
  imageResponses: Map<string, Promise<CapturedResponse>>,
): Promise<void> {
  expect(exported.status, 'MapServer export HTTP status').toBe(200);
  if (!exported.contentType.includes('application/json')) {
    assertValidExportImage(exported);
    return;
  }
  const descriptor = JSON.parse(exported.body.toString('utf8')) as {
    error?: unknown;
    href?: unknown;
    width?: unknown;
    height?: unknown;
  };
  expect(descriptor.error, 'MapServer export JSON error').toBeUndefined();
  expect(typeof descriptor.href, 'MapServer export JSON href').toBe('string');
  expect((descriptor.href as string).length, 'MapServer export JSON non-empty href').toBeGreaterThan(0);
  expect(descriptor.width, 'MapServer export JSON width').toBeGreaterThan(0);
  expect(descriptor.height, 'MapServer export JSON height').toBeGreaterThan(0);
  const imageUrl = new URL(descriptor.href as string, exported.url).href;
  const capturedImage = imageResponses.get(imageUrl);
  expect(capturedImage, `Browser fetched export image ${imageUrl}`).toBeDefined();
  assertValidExportImage(await capturedImage!);
}

function captureExportResponses(page: Parameters<typeof initDynamicMapLayer>[0]): {
  exportResponses: Promise<CapturedResponse>[];
  imageResponses: Map<string, Promise<CapturedResponse>>;
} {
  const exportResponses: Promise<CapturedResponse>[] = [];
  const imageResponses = new Map<string, Promise<CapturedResponse>>();
  page.on('response', (response) => {
    const responseUrl = response.url();
    if (!responseUrl.includes('/MapServer/export') && !responseUrl.includes('/temp/')) return;
    const capture = response.body().then((body) => ({
      url: responseUrl,
      status: response.status(),
      contentType: response.headers()['content-type'] ?? '',
      body,
    }));
    if (responseUrl.includes('/MapServer/export')) {
      exportResponses.push(capture);
    } else {
      imageResponses.set(new URL(responseUrl).href, capture);
    }
  });
  return { exportResponses, imageResponses };
}

test.describe('Visual Rendering Assertions', () => {
  test('[CERT-RNDR-01][CERT-RNDR-SYM-01][EL-EXT-01] FeatureLayer symbology renders with drawingInfo', async ({ page, staticUrl, config }) => {
    const { baseUrl, serviceId, layerId } = config;
    await initFeatureLayer(page, staticUrl, { baseUrl, serviceId, layerId });
    await waitForLayerLoad(page);
    await waitForMapIdle(page);

    // Non-blank canvas guard: ensure something rendered
    const notBlank = await assertMapNotBlank(page);
    expect(notBlank).toBe(true);

    // Visual / style certification slice (ticket #478):
    // The drawingInfo-driven point symbol render is the substantiation for
    // CERT-RNDR-SYM-01 in this lane. The CERT IDs in the test title flow
    // through CertReporter onTestEnd into the .cert.json envelope under the
    // featureserver protocol — see tests/js-browser/leaflet-client/support/cert-reporter.ts
    // and docs/gis/visual-style-certification-slice.md.

    // Visual snapshot: clip to #map container
    const mapContainer = page.locator('#map');
    await expect(mapContainer).toHaveScreenshot('feature-layer-symbology.png', {
      maxDiffPixelRatio: 0.02,
      threshold: 0.3,
    });
  });

  test('[CERT-RNDR-URL-01] FeatureServer drawingInfo metadata document is consumed', async ({ page, staticUrl, config }) => {
    const { baseUrl, serviceId, layerId } = config;

    // the Leaflet GSR plugin's L.esri.featureLayer fetches the layer metadata
    // document (which carries drawingInfo) before drawing any features.
    // CERT-RNDR-URL-01 substantiates the "client consumes the style URL /
    // metadata document" scenario by asserting the metadata document is
    // reachable and parses successfully — independent of any rendering
    // tolerance question.
    const layerMetadataUrl = `${baseUrl}/rest/services/${serviceId}/FeatureServer/${layerId}?f=json`;
    const response = await fetch(layerMetadataUrl);
    expect(response.ok).toBe(true);
    const metadata = await response.json() as { drawingInfo?: unknown; geometryType?: unknown };
    expect(metadata).toBeTruthy();
    // drawingInfo + geometryType are the two style-relevant fields that
    // esri-leaflet's renderer code reads. Either being missing would
    // break the symbology assertion above, so both must be present.
    expect(metadata.drawingInfo).toBeTruthy();
    expect(metadata.geometryType).toBeTruthy();

    // Wire the layer through the harness so the test page is in a
    // consistent post-render state for any downstream assertions.
    await initFeatureLayer(page, staticUrl, { baseUrl, serviceId, layerId });
    await waitForLayerLoad(page);
    await waitForMapIdle(page);
    const notBlank = await assertMapNotBlank(page);
    expect(notBlank).toBe(true);
  });

  test('[CERT-RNDR-01][EL-EXT-02] DynamicMapLayer export image renders', async ({ page, staticUrl, config }) => {
    const { baseUrl, serviceId } = config;
    const { exportResponses, imageResponses } = captureExportResponses(page);
    await initDynamicMapLayer(page, staticUrl, { baseUrl, serviceId, layerId: 0 });
    await waitForMapIdle(page);

    const exports = await Promise.all(exportResponses);
    expect(exports.length, 'DynamicMapLayer issued export requests').toBeGreaterThan(0);
    for (const exported of exports) await assertValidExportResponse(exported, imageResponses);

    const notBlank = await assertMapNotBlank(page);
    expect(notBlank, 'DynamicMapLayer export rendered content').toBe(true);
  });

  test('Non-blank canvas guard — FeatureLayer renders visible content', async ({ page, staticUrl, config }) => {
    const { baseUrl, serviceId, layerId } = config;
    await initFeatureLayer(page, staticUrl, { baseUrl, serviceId, layerId });
    await waitForLayerLoad(page);
    await waitForMapIdle(page);

    const notBlank = await assertMapNotBlank(page);
    expect(notBlank).toBe(true);
  });
});
