import { layout, route } from "@react-router/dev/routes";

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
  layout("routes/portal/authenticated/layout.tsx", [
    route("user/dashboard", "routes/portal/authenticated/dashboard/page.tsx"),
    route("user/customers", "routes/portal/authenticated/customers/page.tsx"),
    route("user/devices", "routes/portal/authenticated/devices/page.tsx"),
  ]),
];
