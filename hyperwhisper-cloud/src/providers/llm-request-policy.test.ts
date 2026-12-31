import { describe, expect, test } from 'bun:test';

import { llmModelRow } from '../lib/llm-models';
import { ANTHROPIC_WRAPPER_INSTRUCTION } from './anthropic';
import { buildCorrectionRequest } from './llm-contract';
import { buildOpenAICompatBody } from './openai-compat-chat';

// Output caps from the llm-models.ts rows.
const ANTHROPIC_MAX_TOKENS = llmModelRow('anthropic', 'claude-haiku-5-5').maxOutputTokens;
const GROQ_MAX_COMPLETION_TOKENS = llmModelRow('groq', 'openai/gpt-oss-120b').maxOutputTokens;

describe('hosted LLM output-limit policy', () => {
  test('does not translate an output cap into the OpenAI request', () => {
    const body = buildOpenAICompatBody('openai', buildCorrectionRequest('system', 'transcript'), 'gpt-6-luna');

    expect(body).not.toHaveProperty('max_tokens');
    expect(body).not.toHaveProperty('max_completion_tokens');
  });

  // Groq is the documented exception to the omit-optional-caps rule: its
  // default ceiling is too low for a cleaned transcript once gpt-oss reasoning
  // tokens are drawn from the same budget.
  test('sends an explicit completion cap on the Groq request', () => {
    const body = buildOpenAICompatBody('groq', buildCorrectionRequest('system', 'transcript'), 'openai/gpt-oss-120b');

    expect(body.max_completion_tokens).toBe(GROQ_MAX_COMPLETION_TOKENS);
    expect(body).not.toHaveProperty('max_tokens');
  });

  test('xAI body keeps its pre-table key order: model, reasoning_effort, payload, stream', () => {
    const body = buildOpenAICompatBody('grok', buildCorrectionRequest('system', 'transcript'), 'grok-4.3');

    expect(Object.keys(body)).toEqual(['model', 'reasoning_effort', 'messages', 'temperature', 'stream']);
  });

  test('Gemini 3.x gets no temperature and a thinking level; a 2.5 id would keep temperature 0 (#3009)', () => {
    // Gemini API changelog 2026-11-02: sampling params removed on 3.x.
    const v38 = buildOpenAICompatBody('gemini', buildCorrectionRequest('system', 'transcript'), 'gemini-3.8-flash');
    expect('temperature' in v38).toBe(false);
    expect(v38.reasoning_effort).toBe('low');
    // No 2.5 PP row is left (resolveLLMModel maps 2.5 ids to 3.8 Flash), but the
    // body builder keeps the 2.5 temperature rule in step with gemini.ts (STT).
    // The retired 2.5-flash-lite reasoning entry is gone, so it sends none.
    const v25 = buildOpenAICompatBody('gemini', buildCorrectionRequest('system', 'transcript'), 'gemini-2.5-flash-lite');
    expect(v25.temperature).toBe(0);
    expect('reasoning_effort' in v25).toBe(false);
  });

  test.each([40_000, 100_000])('Groq leaves room for reasoning on a %i-character correction', (length) => {
    const payload = buildCorrectionRequest('fix grammar', 'a'.repeat(length));
    const body = buildOpenAICompatBody('groq', payload, 'openai/gpt-oss-120b');
    expect(body.max_completion_tokens as number).toBeGreaterThanOrEqual(Math.ceil(length / 4) + 8_000);
  });

  test('Groq leaves room for reasoning on a 20,000-character CJK correction', () => {
    const payload = buildCorrectionRequest('fix grammar', '日本語文'.repeat(5000));
    const body = buildOpenAICompatBody('groq', payload, 'openai/gpt-oss-120b');
    expect(body.max_completion_tokens as number).toBeGreaterThanOrEqual(20_000 + 8_000);
  });

  test('keeps the short-request Groq cap under the free-tier TPM ceiling', () => {
    expect(GROQ_MAX_COMPLETION_TOKENS).toBe(4096);
    expect(GROQ_MAX_COMPLETION_TOKENS).toBeLessThan(8000);
  });

  test('keeps short-request Anthropic max_tokens at 8192', () => {
    expect(ANTHROPIC_MAX_TOKENS).toBe(8192);
  });

  test('keeps Anthropic aligned with the strict cleaned-wrapper contract', () => {
    expect(ANTHROPIC_WRAPPER_INSTRUCTION).toContain('<<CLEANED>>');
    expect(ANTHROPIC_WRAPPER_INSTRUCTION).toContain('<<END>>');
  });
});
