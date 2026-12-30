import { internationalize } from "../workers/middleware/i18n";

/** Exercise the Worker middleware with an empty downstream page. */
export function localeResponse(request: Request) {
  const headers = new Headers();
  const redirect = internationalize(request, headers);
  if (redirect) {
    headers.forEach((value, key) => redirect.headers.append(key, value));
    return redirect;
  }
  return new Response(null, { headers });
}
