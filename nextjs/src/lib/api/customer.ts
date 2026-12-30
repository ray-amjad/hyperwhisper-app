import { queryOptions } from "@tanstack/react-query";
import type { CustomerApi } from "@/src/server/http/app/customer";
import { client, encode, read } from "./client";

export const customerApi = client<CustomerApi>("/api/app/customer");

export const licensesWithCredits = () =>
  queryOptions({
    queryKey: ["customer", "licensesWithCredits", undefined],
    queryFn: () => read(customerApi.licensesWithCredits.$get({ query: {} })),
  });
export const credits = () =>
  queryOptions({
    queryKey: ["customer", "credits", undefined],
    queryFn: () => read(customerApi.credits.$get({ query: {} })),
  });
export const creditHistory = () =>
  queryOptions({
    queryKey: ["customer", "creditHistory", undefined],
    queryFn: () => read(customerApi.creditHistory.$get({ query: {} })),
  });
export const billingProviders = () =>
  queryOptions({
    queryKey: ["customer", "billingProviders", undefined],
    queryFn: () => read(customerApi.billingProviders.$get({ query: {} })),
  });

type KeyInput = { id: string; currentKey: string };
export const rotateAccountKey = (value: KeyInput) =>
  read(customerApi.rotateAccountKey.$post({ json: encode(value) }));
export const deleteAccountKey = (value: KeyInput) =>
  read(customerApi.deleteAccountKey.$post({ json: encode(value) }));
export const issueAccountKey = () =>
  read(customerApi.issueAccountKey.$post({ json: encode(null) }));
export const stripePortalUrl = () =>
  read(customerApi.stripePortalUrl.$post({ json: encode(null) }));
