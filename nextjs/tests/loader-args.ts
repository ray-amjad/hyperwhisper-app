import { RouterContextProvider, type LoaderFunctionArgs } from "react-router";
export function loaderArgs(
  params: LoaderFunctionArgs["params"],
): LoaderFunctionArgs {
  const url = new URL("https://example.test/" + (params.locale ?? ""));
  return {
    params,
    url,
    request: new Request(url),
    context: new RouterContextProvider(),
    pattern: "/:locale",
  };
}
