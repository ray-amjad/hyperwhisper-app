CREATE TABLE "sign_in_email_limits" (
	"email_hash" text PRIMARY KEY NOT NULL,
	"full_at" bigint NOT NULL
);
--> statement-breakpoint
CREATE INDEX "idx_sign_in_email_limits_full_at" ON "sign_in_email_limits" USING btree ("full_at");