import { z } from "zod";

// Validate fields separately. Old clients can send arbitrary additional
// fields and an invalid optional field is treated as absent.
export const key = z.string().trim().min(1);
export const validation = z.object({
  license_key: key,
  device_id: z.string().optional().catch(undefined),
  device_name: z.string().optional().catch(undefined),
  include_credits: z.boolean().optional().catch(false),
  probe_only: z.boolean().optional().catch(false),
});
