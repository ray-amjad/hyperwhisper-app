import { describe, expect, test } from 'bun:test';
import { flyProxyOverheadMs, logJsonEvent } from './logging';

const NOW_MS = Date.UTC(2026, 8, 14, 12, 0, 0);

describe('flyProxyOverheadMs', () => {
  test('accepts a numeric Fly timestamp from now through 59,999 ms ago', () => {
    expect(flyProxyOverheadMs(String(NOW_MS), NOW_MS)).toBe(0);
    expect(flyProxyOverheadMs(String(NOW_MS - 59_999), NOW_MS)).toBe(59_999);
  });

  test('accepts an RFC 1123 Fly timestamp', () => {
    expect(flyProxyOverheadMs(new Date(NOW_MS - 1_000).toUTCString(), NOW_MS)).toBe(1_000);
  });

  test('rejects a timestamp from the future', () => {
    expect(flyProxyOverheadMs(String(NOW_MS + 1), NOW_MS)).toBeUndefined();
  });

  test('rejects a timestamp at the 60-second limit', () => {
    expect(flyProxyOverheadMs(String(NOW_MS - 60_000), NOW_MS)).toBeUndefined();
  });
});

describe('logJsonEvent', () => {
  test('writes event fields as one JSON string at the requested level', () => {
    const originalWarn = console.warn;
    const logged: unknown[][] = [];
    console.warn = (...args: unknown[]) => { logged.push(args); };
    try {
      logJsonEvent('warn', 'provider.retry', { provider: 'test', attempt: 2 });
    } finally {
      console.warn = originalWarn;
    }

    expect(logged).toEqual([[JSON.stringify({ event: 'provider.retry', provider: 'test', attempt: 2 })]]);
  });

  test.each([
    ['BigInt', { value: 1n, stable: 'kept' }],
    ['cycle', (() => { const value: Record<string, unknown> = {}; value.self = value; return { value, stable: 'kept' }; })()],
  ])('keeps the event and does not throw when a detail contains a %s', (_kind, details) => {
    const originalLog = console.log;
    const logged: unknown[][] = [];
    console.log = (...args: unknown[]) => { logged.push(args); };
    try {
      expect(() => logJsonEvent('log', 'provider.serialization_fallback', details)).not.toThrow();
    } finally {
      console.log = originalLog;
    }

    expect(logged).toEqual([[JSON.stringify({ event: 'provider.serialization_fallback', stable: 'kept' })]]);
  });
});
