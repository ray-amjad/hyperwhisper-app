/** Only validation failures carry Zod issues. Business refusals have their own copy. */
export function errorSentence(
  err: { message: string; code?: string; issues?: unknown[] },
  inputSentence: string,
): string {
  return err.code === "BAD_REQUEST" && err.issues?.length
    ? inputSentence
    : err.message;
}
