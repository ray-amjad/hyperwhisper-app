import { isRecord } from "../src/lib/type-guards";

interface TailEnv {
  AXIOM_DATASET?: string;
  AXIOM_TOKEN?: string;
}

const levels = new Set(["debug", "info", "log", "warn", "error"]);

// Exact console labels only. Never copy a suffix, a query or a driver message.
const failures = new Map([
  ["Stripe webhook configuration missing", "stripe.configuration_missing"],
  ["Stripe webhook signature verification failed", "stripe.signature_failed"],
  [
    "Stripe webhook: Error processing credit purchase:",
    "stripe.purchase_failed",
  ],
  ["Stripe webhook: Error processing refund:", "stripe.refund_failed"],
  ["Stripe webhook: Error processing dispute:", "stripe.dispute_failed"],
  ["License activation error:", "license.activation_failed"],
  ["License validation error:", "license.validation_failed"],
  ["Device tracking error:", "license.device_tracking_failed"],
  ["Credits balance error:", "credits.balance_failed"],
  ["Credit deduction failed:", "credits.write_failed"],
  ["Credits deduction error:", "credits.deduction_failed"],
]);
const databaseCodes = [
  "23505",
  "23503",
  "ECONNRESET",
  "ETIMEDOUT",
  "SQLITE_CONSTRAINT",
];

function diagnostics(message: unknown) {
  const args: unknown[] = Array.isArray(message) ? message : [message];
  const [label, fields] = args;
  const event = typeof label === "string" && failures.get(label);

  if (!event) return {};
  if (!isRecord(fields)) return { event };
  const { kind } = fields;

  if (kind !== "DrizzleQueryError" && kind !== "DatabaseError")
    return { event };
  const code = databaseCodes.find((value) => value === fields.code);

  return { event, kind, code };
}

// Console arguments can contain arbitrary request data. Only emit constants.
function category(message: unknown) {
  const first: unknown = Array.isArray(message) ? message[0] : message;

  if (typeof first === "string") {
    if (
      first.startsWith('{"event":"auth.') ||
      first.startsWith("sendMagicLink failed")
    )
      return "auth";
    if (first.startsWith('{"event":"credits.')) return "credits";
    if (first.startsWith("Stripe webhook")) return "stripe";
    if (first.startsWith("Screen API failed")) return "screen";
    if (first.startsWith("License ") || first === "Device tracking error:")
      return "license";
    if (first.startsWith("Credit")) return "credits";
  }

  return "other";
}

export default {
  async tail(events: Pick<TraceItem, "logs">[], env: TailEnv) {
    const dataset = env.AXIOM_DATASET?.trim();
    const token = env.AXIOM_TOKEN?.trim();

    if (!dataset || !token) return;
    const rows = events.flatMap(({ logs }) =>
      logs
        .filter(({ level }) => levels.has(level))
        .map(({ timestamp, level, message }) => ({
          _time: new Date(timestamp).toISOString(),
          level,
          category: category(message),
          ...diagnostics(message),
        })),
    );

    if (!rows.length) return;
    const response = await fetch(
      `https://api.axiom.co/v1/datasets/${encodeURIComponent(dataset)}/ingest`,
      {
        method: "POST",
        redirect: "error",
        headers: {
          Authorization: `Bearer ${token}`,
          "Content-Type": "application/json",
        },
        body: JSON.stringify(rows),
      },
    ).catch(() => undefined);

    if (!response?.ok) throw new Error("Axiom ingest failed");
  },
} satisfies ExportedHandler<TailEnv>;
