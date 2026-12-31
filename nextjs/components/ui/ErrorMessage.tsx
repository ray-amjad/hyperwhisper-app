import type { ComponentProps } from "react";

type ErrorMessageProps = Pick<
  ComponentProps<"p">,
  "children" | "className" | "id" | "aria-live"
> & {
  role?: "alert" | "status";
};

export function ErrorMessage({
  className = "",
  role = "alert",
  ...props
}: ErrorMessageProps) {
  return (
    <p
      className={`rounded-xl border border-red-400/30 bg-red-500/[.12] p-3 text-center text-sm text-red-300 [overflow-wrap:anywhere] empty:hidden ${className}`}
      role={role}
      {...props}
    />
  );
}
