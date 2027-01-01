// A real redis-server for suites that run the Lua scripts, behind a client with
// `@upstash/redis`'s replies: strings are JSON-parsed, nested ones too, and a
// script the server has not seen answers NOSCRIPT. Every command is recorded,
// because each one is a round trip in production.

import { afterAll, beforeAll } from 'bun:test';
import type { Redis } from '@upstash/redis';
import type { RedisStore } from '../lib/redis-core';

export const redisServerPath = Bun.which('redis-server');

function parseReply(value: unknown): unknown {
  if (Array.isArray(value)) return value.map(parseReply);
  if (typeof value !== 'string') return value;
  try {
    return JSON.parse(value);
  } catch {
    return value;
  }
}

const text = (value: unknown): string => (typeof value === 'string' ? value : JSON.stringify(value));

export interface TestRedis {
  /** The commands the service uses, typed as the client it expects. */
  client: Redis;
  /** Names of the commands sent through `client`, in order. */
  commands: string[];
  /** A raw command, not recorded and not parsed. */
  send(command: string, ...args: string[]): Promise<unknown>;
  stop(): void;
}

export async function startTestRedis(): Promise<TestRedis> {
  if (!redisServerPath) throw new Error('no redis-server on PATH');
  const port = 20_000 + Math.floor(Math.random() * 20_000);
  const server = Bun.spawn([redisServerPath, '--port', String(port), '--save', '', '--appendonly', 'no'], {
    stdout: 'ignore',
    stderr: 'ignore',
  });
  const connection = new Bun.RedisClient(`redis://127.0.0.1:${port}`);
  const commands: string[] = [];
  const run = async (command: string, args: string[]): Promise<unknown> => {
    commands.push(command);
    return parseReply(await connection.send(command, args));
  };
  const script = (command: string) => (body: string, keys: string[], args: unknown[]) => (
    run(command, [body, String(keys.length), ...keys, ...args.map(text)])
  );
  const client = {
    get: (key: string) => run('GET', [key]),
    set: (key: string, value: unknown, opts: { ex: number; nx?: boolean }) =>
      run('SET', [key, text(value), 'EX', String(opts.ex), ...(opts.nx ? ['NX'] : [])]),
    eval: script('EVAL'),
    evalsha: script('EVALSHA'),
  } as unknown as Redis;
  const redis: TestRedis = {
    client,
    commands,
    send: (command, ...args) => connection.send(command, args),
    stop() {
      connection.close();
      server.kill();
    },
  };
  for (let attempt = 0; attempt < 100; attempt += 1) {
    try {
      await redis.send('PING');
      return redis;
    } catch {
      await Bun.sleep(50);
    }
  }
  redis.stop();
  throw new Error('redis-server did not start');
}

/**
 * One server for the enclosing suite. The cache and hold scripts use the raw
 * EVAL reply, unlike the recursive JSON decoding on TestRedis.client.
 */
export function useRedisServer() {
  let redis: TestRedis;
  if (redisServerPath) {
    beforeAll(async () => { redis = await startTestRedis(); });
    afterAll(() => { redis?.stop(); });
  }

  const send = (command: string, ...args: string[]) => redis.send(command, ...args);
  const store: RedisStore = {
    async get<TData = unknown>(key: string): Promise<TData | null> {
      const raw = await send('GET', key) as string | null;
      return raw === null ? null : JSON.parse(raw) as TData;
    },
    set(key, value, opts) {
      return send('SET', key, JSON.stringify(value), 'EX', String(opts.ex));
    },
    async eval<TArgs extends unknown[], TData = unknown>(script: string, keys: string[], args: TArgs): Promise<TData> {
      return await send('EVAL', script, String(keys.length), ...keys, ...args.map(String)) as TData;
    },
  };
  return { send, store: () => store };
}
