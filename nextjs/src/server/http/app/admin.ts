import { Hono } from "hono";
import { z } from "zod";
import {
  answer,
  input,
  jsonBody,
  queryBody,
  ownOrigin,
  screenError,
  requireAdmin,
  type ScreenEnv,
} from "./shared";
import * as statsActions from "@/src/lib/portal/admin/stats";
import * as devicesActions from "@/src/lib/portal/admin/devices";
import * as customersActions from "@/src/lib/portal/admin/customers";

export const admin = new Hono<ScreenEnv>()
  .onError(screenError)
  .use(ownOrigin)
  .use(requireAdmin)
  .get("/stats/get", input("query", z.object({})), async (c) =>
    answer(c, await statsActions.get()),
  )
  .get(
    "/devices/list",
    input("query", queryBody(devicesActions.listInput)),
    async (c) => answer(c, await devicesActions.list(c.req.valid("query"))),
  )
  .get(
    "/devices/forLicense",
    input("query", queryBody(devicesActions.forLicenseInput)),
    async (c) =>
      answer(c, await devicesActions.forLicense(c.req.valid("query"))),
  )
  .get(
    "/customers/list",
    input("query", queryBody(customersActions.listInput)),
    async (c) => answer(c, await customersActions.list(c.req.valid("query"))),
  )
  .post(
    "/customers/updateEmail",
    input("json", jsonBody(customersActions.updateEmailInput)),
    async (c) =>
      answer(
        c,
        await customersActions.updateEmail(c.var.caller, c.req.valid("json")),
      ),
  )
  .post(
    "/customers/grant",
    input("json", jsonBody(customersActions.grantInput)),
    async (c) =>
      answer(
        c,
        await customersActions.grant(c.var.caller, c.req.valid("json")),
      ),
  )
  .post(
    "/customers/addCredits",
    input("json", jsonBody(customersActions.addCreditsInput)),
    async (c) =>
      answer(
        c,
        await customersActions.addCredits(c.var.caller, c.req.valid("json")),
      ),
  )
  .post(
    "/customers/refund",
    input("json", jsonBody(customersActions.refundInput)),
    async (c) =>
      answer(
        c,
        await customersActions.refund(c.var.caller, c.req.valid("json")),
      ),
  );
export type AdminApi = typeof admin;
