import { route } from "@react-router/dev/routes";

export const portal = [
  ...[
    "checkout",
    "customer",
    "customer/dashboard",
    "customer/sign-in",
    "manage-billing",
    "user",
  ].map((path) =>
    route(path, "routes/portal/legacy.tsx", { id: "legacy/" + path }),
  ),
  route("user/sign-in", "routes/portal/sign-in.tsx"),
  ...["dashboard", "customers", "devices"].map((path) =>
    route("user/" + path, "routes/portal/access.tsx", { id: "portal/" + path }),
  ),
];
