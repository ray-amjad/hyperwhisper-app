CREATE TABLE "credit_deduction_keys" (
	"idempotency_key" text PRIMARY KEY NOT NULL,
	"account_key_id" uuid NOT NULL,
	"amount" numeric(20, 2) NOT NULL,
	"credits_remaining" numeric(20, 2),
	"created_at" timestamp with time zone DEFAULT now() NOT NULL
);
--> statement-breakpoint
CREATE INDEX "credit_deduction_keys_created_at_idx" ON "credit_deduction_keys" USING btree ("created_at");