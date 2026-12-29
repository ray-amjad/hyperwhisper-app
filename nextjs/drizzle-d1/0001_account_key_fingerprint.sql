ALTER TABLE `account_keys` ADD `key_hash` text;--> statement-breakpoint
ALTER TABLE `account_keys` ADD `key_hint` text;--> statement-breakpoint
CREATE UNIQUE INDEX `idx_account_keys_key_hash` ON `account_keys` (`key_hash`);