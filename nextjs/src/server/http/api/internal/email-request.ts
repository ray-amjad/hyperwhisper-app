import { z } from "zod";
import { timingSafeEqualSecret } from "@/lib/security/timing-safe-secret";
import { env } from "@/src/env/server.mjs";
import { isRecord } from "@/src/lib/type-guards";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";

type InternalEmailRequestResult =
  | { email: string }
  | { response: Response };

export async function parseInternalEmailRequest(
  request: Request,
): Promise<InternalEmailRequestResult> {
  const secret = request.headers.get("x-internal-secret");
  if (!timingSafeEqualSecret(secret, env.HYPERWHISPER_INTERNAL_SECRET)) {
    return {
      response: Response.json({ error: "Unauthorized" }, { status: 401 }),
    };
  }

  try {
    const body: unknown = await request.json();
    const parsed = z.object({ email: z.string().min(1) }).safeParse(body);
    if (!parsed.success) {
      // Same "our services disagree about the wire format" event as the catch
      // branch below (#851 / #1226). A mis-keyed body still carries an address,
      // so log only the pathname and the type of `email`, never a body value.
      console.warn("internal email request: email missing", {
        path: new URL(request.url).pathname,
        emailType: isRecord(body) ? typeof body.email : "no-body-object",
      });

      return {
        response: Response.json(
          { error: "email is required" },
          { status: 400 },
        ),
      };
    }
    const email = parsed.data.email.toLowerCase().trim();
    return { email };
  } catch (err) {
    // A 400 here means our own services disagree about the wire format (#851).
    // The pathname tells grant-license from licenses-for-email; the body
    // carries an email, so only the helper's safe fields are logged.
    console.warn("internal email request: body did not parse", {
      path: new URL(request.url).pathname,
      ...unparseableRequestFields(request, err),
    });
    return {
      response: Response.json(
        { error: "Invalid JSON body" },
        { status: 400 },
      ),
    };
  }
}
