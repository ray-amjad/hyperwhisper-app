import { securityHeaders } from "@/config/security-headers.mjs";

export function secureResponse(result: Response) {
  const response = new Response(result.body, result);
  for (const { key, value } of securityHeaders)
    response.headers.set(key, value);
  return response;
}
