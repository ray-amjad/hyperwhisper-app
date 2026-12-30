import { infiniteQueryOptions, queryOptions } from "@tanstack/react-query";
import type { AdminApi } from "@/src/server/http/app/admin";
import { client, encode, read } from "./client";

export const adminApi = client<AdminApi>("/api/app/admin");

const query = <T>(value: T) => ({ input: JSON.stringify(encode(value)) });

export const stats = () =>
  queryOptions({
    queryKey: ["admin", "stats.get", undefined],
    queryFn: () => read(adminApi.stats.get.$get({ query: {} })),
  });
export const customers = (input: { search?: string; page?: number }) =>
  queryOptions({
    queryKey: ["admin", "customers.list", input],
    queryFn: () => read(adminApi.customers.list.$get({ query: query(input) })),
  });

type Page = { days?: number; search?: string; limit?: number };
export const devices = (input: Page) =>
  infiniteQueryOptions({
    queryKey: ["admin", "devices.list", input],
    initialPageParam: null as number | null,
    queryFn: ({ pageParam }) =>
      read(
        adminApi.devices.list.$get({
          query: query({ ...input, cursor: pageParam }),
        }),
      ),
    getNextPageParam: (lastPage) => lastPage.nextCursor ?? undefined,
  });
export const devicesForLicense = (input: Page & { licenseKeyId: string }) =>
  infiniteQueryOptions({
    queryKey: ["admin", "devices.forLicense", input],
    initialPageParam: null as number | null,
    queryFn: ({ pageParam }) =>
      read(
        adminApi.devices.forLicense.$get({
          query: query({ ...input, cursor: pageParam }),
        }),
      ),
    getNextPageParam: (lastPage) => lastPage.nextCursor ?? undefined,
  });

export const grant = (value: { email: string }) =>
  read(adminApi.customers.grant.$post({ json: encode(value) }));
export const refund = (value: {
  licenseKeyId: string;
  revokeLicense: boolean;
}) => read(adminApi.customers.refund.$post({ json: encode(value) }));
export const addCredits = (value: { licenseKeyId: string; amount: number }) =>
  read(adminApi.customers.addCredits.$post({ json: encode(value) }));
export const updateEmail = (value: { userId: string; newEmail: string }) =>
  read(adminApi.customers.updateEmail.$post({ json: encode(value) }));
