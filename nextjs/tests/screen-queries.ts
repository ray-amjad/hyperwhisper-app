import { createRequire } from "node:module";
import * as reactQuery from "@tanstack/react-query";
import { moduleMock } from "./module-mock";

// Keep the real query options (including cursor and placeholder behavior).
// Only replace the hooks that would start a network operation.
export function mockScreenQueries(
  responses: Record<string, (...args: never[]) => unknown>,
) {
  function query(options: { queryKey: [string, string, unknown] }) {
    const [group, name, input] = options.queryKey;
    return Reflect.apply(responses[group + "." + name], null, [input, options]);
  }
  moduleMock.module(
    createRequire(import.meta.url).resolve("@tanstack/react-query"),
    {
      namedExports: {
        ...reactQuery,
        useQuery: query,
        useInfiniteQuery: query,
        useMutation: ({ mutationFn }: { mutationFn: { name: string } }) => {
          const name = mutationFn.name;
          return responses[
            name === "stripePortalUrl"
              ? "customer." + name
              : "admin.customers." + name
          ]();
        },
        useQueryClient: () => ({ invalidateQueries: responses.invalidate }),
      },
    },
  );
}
