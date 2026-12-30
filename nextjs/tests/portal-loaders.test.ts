import assert from "node:assert/strict";
import test from "node:test";
import { RouterContextProvider, type LoaderFunctionArgs } from "react-router";
import { moduleMock, moduleUrl } from "./module-mock";

const reads: Request[] = [];
let session: unknown;
moduleMock.module(moduleUrl("../app/lib/session.server.ts"), {
  namedExports: {
    getPortalSession: async (request: Request) => {
      reads.push(request);
      return session;
    },
  },
});

for (const view of [
  "app/routes/portal/SignInClient",
  "app/routes/portal/authenticated/dashboard/UserDashboardClient",
  "app/routes/portal/authenticated/customers/CustomersClient",
  "app/routes/portal/authenticated/devices/DevicesClient",
  "components/user/SessionRefresher",
  "components/user/UserHeader",
  "components/user/UserSidebar",
]) {
  moduleMock.module(moduleUrl("../" + view + ".tsx"), {
    defaultExport: assert.fail,
  });
}

const email = "reader@example.test";
function signedIn(role: string, signInMethod = "email") {
  return {
    user: { role, email, key: "private", hash: "private" },
    session: { signInMethod, token: "private" },
  };
}

// A single-route data request can run any child without its layout.
async function run(
  path: string,
  loader: (args: LoaderFunctionArgs) => Promise<unknown>,
  locale = "en",
) {
  const url = new URL(`/${locale}/${path}`, "https://example.test");
  const raw = new URL(url);
  raw.pathname += ".data";
  raw.searchParams.set("_routes", "only-this-route");
  const request = new Request(raw);
  reads.length = 0;
  try {
    return await loader({
      request,
      params: { locale },
      url,
      pattern: "/:locale/" + path.split("?")[0],
      context: new RouterContextProvider(),
    });
  } finally {
    assert.equal(reads.length, 1, path);
    assert.equal(reads[0], request);
  }
}

function redirects(location: string) {
  return (error: unknown) => {
    assert.ok(error instanceof Response);
    assert.equal(error.status, 307);
    assert.equal(error.headers.get("location"), location);
    return true;
  };
}

test("each authenticated loader checks its own request and exposes only view data", async () => {
  const layout = await import("../app/routes/portal/authenticated/layout");
  const dashboard = await import(
    "../app/routes/portal/authenticated/dashboard/page"
  );
  const devices = await import(
    "../app/routes/portal/authenticated/devices/page"
  );
  const customers = await import(
    "../app/routes/portal/authenticated/customers/page"
  );
  for (const [path, { loader }, expected, needsAdmin] of [
    ["user/dashboard", layout, { locale: "en", email, isAdmin: true }, false],
    [
      "user/dashboard",
      dashboard,
      { metadata: { title: "My Account" }, email, canRotateKeys: true },
      false,
    ],
    [
      "user/devices",
      devices,
      { metadata: { title: "Device Activations" } },
      true,
    ],
    [
      "user/customers",
      customers,
      { metadata: { title: "Customer Management" } },
      true,
    ],
  ] as const) {
    session = null;
    await assert.rejects(run(path, loader), redirects("/en/user/sign-in"));
    if (needsAdmin) {
      for (session of [signedIn("user"), signedIn("admin", "account_key")]) {
        await assert.rejects(
          run(path, loader),
          redirects("/en/user/dashboard"),
        );
      }
    }
    session = signedIn("admin");
    assert.deepEqual(await run(path, loader), expected);
  }
});

test("sign-in and legacy loaders consult the session even on independent data requests", async () => {
  const signIn = await import("../app/routes/portal/sign-in");
  const legacy = await import("../app/routes/portal/legacy");
  session = signedIn("user");
  await assert.rejects(
    run("user/sign-in?returnTo=/en/user/devices", signIn.loader),
    redirects("/en/user/devices"),
  );
  await assert.rejects(
    run("user/sign-in?returnTo=/en/user/sign-in", signIn.loader),
    redirects("/en/user/dashboard"),
  );
  for (const [path, target] of [
    ["user", "user/dashboard"],
    ["customer", "user"],
    ["customer/dashboard", "user/dashboard"],
    ["customer/sign-in", "user/sign-in"],
    ["manage-billing", "user/dashboard"],
  ]) {
    await assert.rejects(run(path, legacy.loader), redirects("/en/" + target));
  }
});

test("the dashboard tab uses the account language", async () => {
  const { loader } = await import("../app/routes/portal/authenticated/dashboard/page");
  session = signedIn("user");
  assert.deepEqual(await run("user/dashboard", loader, "de"), {
    metadata: { title: "Mein Konto" },
    email,
    canRotateKeys: true,
  });
});
