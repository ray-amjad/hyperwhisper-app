import { auth } from "@/src/lib/auth";

export const GET = (request:Request) => auth.handler(request);
export const POST = GET;
