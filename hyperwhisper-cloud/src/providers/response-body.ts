// BOUNDED RESPONSE BODY READS
//
// `fetchWithTimeout` clears its timer once the response headers arrive, so an
// upstream that sent headers and then went silent held the request until the
// runtime gave up (about 360 s measured on Bun) before the chain could fail
// over. `fetchWithTimeout` registers every response here, and every body read
// goes through `readBodyText`, which gives up once no byte has arrived for that
// same budget.
//
// The timer restarts on every chunk, so it only ends silence: a long reply that
// is slow but still arriving must finish, because the vendor has already done
// (and billed) the work. It sees decoded data, so `fetchWithTimeout` does not
// offer an encoding whose decoder holds the data back.

interface BodyBudget {
  /** Longest wait for the next byte. */
  timeoutMs: number;
  /** Closes the upstream connection. */
  abort: () => void;
}

const budgets = new WeakMap<Response, BodyBudget>();

export function limitBodyRead(response: Response, budget: BodyBudget): void {
  budgets.set(response, budget);
}

export function isBodyTimeout(error: unknown): boolean {
  return error instanceof Error && error.name === 'TimeoutError';
}

/**
 * `response.text()`, bounded when the response came from `fetchWithTimeout`:
 * after `timeoutMs` without a byte it closes the connection and rejects with a
 * `TimeoutError`. Any other response (the LLM calls run their own timer) is
 * read unbounded.
 */
export async function readBodyText(response: Response): Promise<string> {
  const budget = budgets.get(response);
  if (!budget || !response.body) return response.text();

  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let text = '';
  for (;;) {
    const { done, value } = await withinBudget(reader.read(), budget);
    if (done) return text + decoder.decode();
    text += decoder.decode(value, { stream: true });
  }
}

async function withinBudget<T>(read: Promise<T>, budget: BodyBudget): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const silent = new Promise<never>((_, reject) => {
    timer = setTimeout(() => {
      reject(new DOMException(`response body timeout after ${budget.timeoutMs}ms without data`, 'TimeoutError'));
      budget.abort();
    }, budget.timeoutMs);
  });
  try {
    return await Promise.race([read, silent]);
  } finally {
    clearTimeout(timer);
  }
}
