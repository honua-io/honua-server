import { describe, it, expect, vi, beforeEach } from 'vitest';
import type { FullResult, TestCase, TestResult } from '@playwright/test/reporter';

const { writeFileSyncMock, mkdirSyncMock } = vi.hoisted(() => ({
  writeFileSyncMock: vi.fn(),
  mkdirSyncMock: vi.fn(),
}));

vi.mock('node:fs', async (importOriginal) => {
  const actual = await importOriginal<typeof import('node:fs')>();
  return {
    ...actual,
    mkdirSync: mkdirSyncMock,
    writeFileSync: writeFileSyncMock,
  };
});

import CesiumCertReporter from '../js-browser/cesium/support/cert-reporter.js';
import MapLibreCertReporter from '../js-browser/maplibre/support/cert-reporter.js';

interface ReporterCase {
  name: string;
  create: () => { onTestEnd: (test: TestCase, result: TestResult) => void; onEnd: (result: FullResult) => Promise<void> };
  file: string;
}

const REPORTERS: ReporterCase[] = [
  {
    name: 'cesium',
    create: () => new CesiumCertReporter(),
    file: '/repo/tests/js-browser/cesium/wms-imagery.spec.ts',
  },
  {
    name: 'maplibre',
    create: () => new MapLibreCertReporter(),
    file: '/repo/tests/js-browser/maplibre/tile-rendering.spec.ts',
  },
];

function makeTestCase(title: string, file: string): TestCase {
  return { title, location: { file, line: 1, column: 1 } } as unknown as TestCase;
}

function makeTestResult(status: TestResult['status'], message?: string): TestResult {
  return {
    status,
    duration: 42,
    errors: message ? [{ message }] : [],
  } as unknown as TestResult;
}

function readEmittedResults(): Array<{ test_case_id: string; status: string; notes: string }> {
  expect(writeFileSyncMock).toHaveBeenCalledTimes(1);
  const raw = writeFileSyncMock.mock.calls[0][1] as string;
  return (JSON.parse(raw) as { results: Array<{ test_case_id: string; status: string; notes: string }> }).results;
}

describe.each(REPORTERS)('$name cert reporter', ({ create, file }) => {
  beforeEach(() => {
    writeFileSyncMock.mockReset();
    mkdirSyncMock.mockReset();
  });

  it('records timedOut and interrupted outcomes as fail with error notes and preserves skipped', async () => {
    const reporter = create();
    reporter.onTestEnd(makeTestCase('[CERT-CONN-01] timeout test', file), makeTestResult('timedOut', 'Exceeded 60s timeout'));
    reporter.onTestEnd(makeTestCase('[CERT-DISC-01] interrupt test', file), makeTestResult('interrupted', 'Run aborted'));
    reporter.onTestEnd(makeTestCase('[CERT-RNDR-01] skipped test', file), makeTestResult('skipped'));

    await reporter.onEnd({ status: 'failed' } as FullResult);

    const results = readEmittedResults();
    const byId = new Map(results.map((r) => [r.test_case_id, r]));

    expect(byId.get('CERT-CONN-01')?.status).toBe('fail');
    expect(byId.get('CERT-CONN-01')?.notes).toContain('Exceeded 60s timeout');
    expect(byId.get('CERT-DISC-01')?.status).toBe('fail');
    expect(byId.get('CERT-DISC-01')?.notes).toContain('Run aborted');
    expect(byId.get('CERT-RNDR-01')?.status).toBe('skip');
    expect(byId.get('CERT-RNDR-01')?.notes).toBe('');
  });

  it.each(['interrupted', 'timedout'] as const)('skips emitting evidence when FullResult status is %s', async (runStatus) => {
    const warnSpy = vi.spyOn(console, 'warn').mockImplementation(() => {});
    try {
      const reporter = create();
      reporter.onTestEnd(makeTestCase('[CERT-CONN-01] pass test', file), makeTestResult('passed'));
      await reporter.onEnd({ status: runStatus } as FullResult);

      expect(writeFileSyncMock).not.toHaveBeenCalled();
    } finally {
      warnSpy.mockRestore();
    }
  });
});
