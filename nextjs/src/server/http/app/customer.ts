import { Hono } from "hono";
import { z } from "zod";
import {
  answer,
  input,
  jsonBody,
  ownOrigin,
  screenError,
  requireUser,
  type ScreenEnv,
} from "./shared";
import * as customerActions from "@/src/lib/portal/customer";

export const customer = new Hono<ScreenEnv>()
  .onError(screenError)
  .use(ownOrigin)
  .use(requireUser)
  .get("/licensesWithCredits", input("query", z.object({})), async (c) =>
    answer(c, await customerActions.licensesWithCredits(c.var.caller)),
  )
  .get("/credits", input("query", z.object({})), async (c) =>
    answer(c, await customerActions.credits(c.var.caller)),
  )
  .get("/creditHistory", input("query", z.object({})), async (c) =>
    answer(c, await customerActions.creditHistory(c.var.caller)),
  )
  .get("/billingProviders", input("query", z.object({})), async (c) =>
    answer(c, await customerActions.billingProviders(c.var.caller)),
  )
  .post(
    "/stripePortalUrl",
    input("json", jsonBody(z.nullish(z.never()))),
    async (c) => answer(c, await customerActions.stripePortalUrl(c.var.caller)),
  )
  .post(
    "/rotateAccountKey",
    input("json", jsonBody(customerActions.rotateAccountKeyInput)),
    async (c) =>
      answer(
        c,
        await customerActions.rotateAccountKey(
          c.var.caller,
          c.req.valid("json"),
        ),
      ),
  )
  .post(
    "/issueAccountKey",
    input("json", jsonBody(z.nullish(z.never()))),
    async (c) => answer(c, await customerActions.issueAccountKey(c.var.caller)),
  )
  .post(
    "/deleteAccountKey",
    input("json", jsonBody(customerActions.deleteAccountKeyInput)),
    async (c) =>
      answer(
        c,
        await customerActions.deleteAccountKey(
          c.var.caller,
          c.req.valid("json"),
        ),
      ),
  );
export type CustomerApi = typeof customer;
