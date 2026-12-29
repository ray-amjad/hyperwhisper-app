import { llmsFullTxt } from "@/lib/docs/llms";


export function GET() {
  return new Response(llmsFullTxt(), {
    headers: { "content-type": "text/plain; charset=utf-8" },
  });
}
