import { createContext, redirectDocument } from "react-router";

export const navigationRedirect = createContext<Response | null>(null);

// A slash redirect or a sign-in return address can lead outside the page
// routes. Hono resources need a document request, never a second data fetch.
export function followRedirect(response: Response) {
  const target = response.headers.get("Location");
  if (!target) return response;
  const path = target.split(/[?#]/, 1)[0];
  if (
    /^\/(?:api|models|docs-md)(?:\/|$)/.test(path) ||
    path.endsWith("/user/auth/sign-out") ||
    /\.[^/]+$/.test(path) ||
    path.includes("//")
  )
    return redirectDocument(target, {
      status: response.status,
      headers: response.headers,
    });
  return response;
}
