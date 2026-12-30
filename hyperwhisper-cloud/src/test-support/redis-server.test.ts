import { describe, expect, test } from 'bun:test';
import { redisServerPath, useRedisServer } from './redis-server';

describe.skipIf(!redisServerPath)('redis-server test store', () => {
  const { store, send } = useRedisServer();

  test('GET decodes stored JSON while EVAL returns the raw reply', async () => {
    await store().set('fixture', { count: 1 }, { ex: 60 });
    expect(await store().get<{ count: number }>('fixture')).toEqual({ count: 1 });
    expect(await store().eval<number[], string[]>('return {redis.call("GET", KEYS[1]), ARGV[1]}', ['fixture'], [2]))
      .toEqual(['{"count":1}', '2']);
    expect(Number(await send('TTL', 'fixture'))).toBeGreaterThan(0);
  });
});
