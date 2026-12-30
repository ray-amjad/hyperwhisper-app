ALTER TABLE "account_keys" ADD COLUMN "key_hash" text;--> statement-breakpoint
ALTER TABLE "account_keys" ADD COLUMN "key_hint" text;--> statement-breakpoint
CREATE UNIQUE INDEX "idx_account_keys_key_hash" ON "account_keys" USING btree ("key_hash");