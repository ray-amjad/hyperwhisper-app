import { queryOptions } from "@tanstack/react-query";
import type { DownloadApi } from "@/src/server/http/app/download";
import { client, encode, read } from "./client";

export const downloadApi = client<DownloadApi>("/api/app/download");

export const latestUrl = () =>
  queryOptions({
    queryKey: ["download", "getLatestUrl", undefined],
    queryFn: () => read(downloadApi.getLatestUrl.$get({ query: {} })),
  });

export const recordDownload = (value: { email: string }) =>
  read(downloadApi.recordDownload.$post({ json: encode(value) }));
