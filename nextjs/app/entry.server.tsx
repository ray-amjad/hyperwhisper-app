import { renderToReadableStream } from "react-dom/server";
import {
  isRouteErrorResponse,
  ServerRouter,
  type EntryContext,
  type HandleErrorFunction,
} from "react-router";

import type { LocaleData } from "./lib/layout";
import { headers as missingHeaders } from "./routes/system/not-found";

import { reportError } from "@/sentry.server.config";

export const handleError: HandleErrorFunction = (error, { request }) => {
  if (
    request.signal.aborted ||
    (isRouteErrorResponse(error) && error.status < 500)
  )
    return;
  reportError(error, request.method, "*", "render");
};

export default async function handleRequest(
  request: Request,
  status: number,
  headers: Headers,
  context: EntryContext,
) {
  const body = await renderToReadableStream(
    <ServerRouter context={context} url={request.url} />,
    {
      signal: request.signal,
      onError(error) {
        status = 500;
        if (!request.signal.aborted)
          reportError(
            error,
            request.method,
            context.staticHandlerContext.matches
              .map((m) => m.route.path)
              .filter(Boolean)
              .join("/"),
            "render",
          );
      },
    },
  );
  await body.allReady;

  const rootError: unknown = context.staticHandlerContext.errors?.root;
  const errorData = isRouteErrorResponse(rootError)
    ? (rootError.data as LocaleData | null)
    : null;
  if (
    status === 404 &&
    (new URL(request.url).pathname.startsWith("/docs/") || errorData?.unmatched)
  )
    headers.set("Link", missingHeaders().Link);
  headers.set("Content-Type", "text/html; charset=utf-8");
  return new Response(body, { status, headers });
}
