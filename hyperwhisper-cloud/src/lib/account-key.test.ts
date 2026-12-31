import { describe, expect, test } from 'bun:test';
import { bearerAccountKey } from './account-key';

describe('bearerAccountKey', () => {
  test.each([
    ['Bearer HW-key', 'HW-key'],
    ['bearer   HW-key ', 'HW-key'],
    // No key: the caller goes on to the query, so an unrelated header breaks no old client.
    [undefined, undefined],
    ['', undefined],
    ['Bearer', undefined],
    ['Bearer   ', undefined],
    ['HW-key', undefined],
    ['Basic SFctdXNlcjpwYXNz', undefined],
    ['Bearerish HW-key', undefined],
  ])('%p gives %p', (header, key) => {
    expect(bearerAccountKey(header)).toBe(key);
  });
});
