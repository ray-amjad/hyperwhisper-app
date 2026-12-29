import { renderToReadableStream } from "react-dom/server";
import {
  isRouteErrorResponse,
  ServerRouter,
  type EntryContext,
  type HandleErrorFunction,
} from "react-router";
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
  headers.set("Content-Type", "text/html; charset=utf-8");
  return new Response(body, { status, headers });
}
