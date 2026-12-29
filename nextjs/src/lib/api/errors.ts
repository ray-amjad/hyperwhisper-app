export const status = {
  BAD_REQUEST: 400,
  UNAUTHORIZED: 401,
  PAYMENT_REQUIRED: 402,
  FORBIDDEN: 403,
  NOT_FOUND: 404,
  CONFLICT: 409,
  PRECONDITION_FAILED: 412,
  TOO_MANY_REQUESTS: 429,
  INTERNAL_SERVER_ERROR: 500,
} as const;

export interface Failure {
  code: keyof typeof status;
  message: string;
  issues?: unknown[];
}

export class ApiError extends Error {
  readonly code: Failure["code"];
  readonly issues?: unknown[];
  constructor({ code, message, issues, cause }: Failure & { cause?: unknown }) {
    super(message, { cause });
    this.name = "ApiError";
    this.code = code;
    this.issues = issues;
  }
}
