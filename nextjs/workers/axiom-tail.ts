interface TailEnv {
  AXIOM_DATASET?: string;
  AXIOM_TOKEN?: string;
}

const levels = new Set(["debug", "info", "log", "warn", "error"]);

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
    if (first.startsWith("License ")) return "license";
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
