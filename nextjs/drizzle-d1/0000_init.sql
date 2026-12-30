CREATE TABLE `account` (
	`id` text PRIMARY KEY NOT NULL,
	`account_id` text NOT NULL,
	`provider_id` text NOT NULL,
	`user_id` text NOT NULL,
	`access_token` text,
	`refresh_token` text,
	`id_token` text,
	`access_token_expires_at` integer,
	`refresh_token_expires_at` integer,
	`scope` text,
	`password` text,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`updated_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	FOREIGN KEY (`user_id`) REFERENCES `user`(`id`) ON UPDATE no action ON DELETE cascade
);
--> statement-breakpoint
CREATE INDEX `account_user_id_idx` ON `account` (`user_id`);--> statement-breakpoint
CREATE TABLE `account_keys` (
	`id` text PRIMARY KEY NOT NULL,
	`user_id` text NOT NULL,
	`key` text NOT NULL,
	`email` text NOT NULL,
	`status` text DEFAULT 'granted' NOT NULL,
	`polar_license_key_id` text,
	`polar_customer_id` text,
	`stripe_customer_id` text,
	`stripe_session_id` text,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	FOREIGN KEY (`user_id`) REFERENCES `user`(`id`) ON UPDATE no action ON DELETE cascade
);
--> statement-breakpoint
CREATE UNIQUE INDEX `idx_account_keys_stripe_session` ON `account_keys` (`stripe_session_id`);--> statement-breakpoint
CREATE UNIQUE INDEX `idx_account_keys_polar_license_key_id` ON `account_keys` (`polar_license_key_id`);--> statement-breakpoint
CREATE INDEX `idx_account_keys_email` ON `account_keys` (`email`);--> statement-breakpoint
CREATE UNIQUE INDEX `idx_account_keys_key` ON `account_keys` (`key`);--> statement-breakpoint
CREATE INDEX `idx_account_keys_user_id` ON `account_keys` (`user_id`);--> statement-breakpoint
CREATE INDEX `idx_account_keys_polar_customer` ON `account_keys` (`polar_customer_id`);--> statement-breakpoint
CREATE INDEX `idx_account_keys_stripe_customer` ON `account_keys` (`stripe_customer_id`);--> statement-breakpoint
CREATE TABLE `blog_posts` (
	`id` text PRIMARY KEY NOT NULL,
	`external_id` text NOT NULL,
	`source` text DEFAULT 'outrank' NOT NULL,
	`locale` text DEFAULT 'en' NOT NULL,
	`slug` text NOT NULL,
	`title` text NOT NULL,
	`description` text,
	`content_markdown` text NOT NULL,
	`content_html` text NOT NULL,
	`image_url` text,
	`image_alt` text,
	`tags` text DEFAULT '[]' NOT NULL,
	`published_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`updated_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL
);
--> statement-breakpoint
CREATE UNIQUE INDEX `blog_posts_external_id_unique` ON `blog_posts` (`external_id`);--> statement-breakpoint
CREATE UNIQUE INDEX `blog_posts_locale_slug_unique` ON `blog_posts` (`locale`,`slug`);--> statement-breakpoint
CREATE INDEX `blog_posts_published_at_idx` ON `blog_posts` (`published_at`);--> statement-breakpoint
CREATE TABLE `credit_balances` (
	`id` text PRIMARY KEY NOT NULL,
	`user_id` text NOT NULL,
	`balance` integer DEFAULT '0' NOT NULL,
	`updated_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	FOREIGN KEY (`user_id`) REFERENCES `user`(`id`) ON UPDATE no action ON DELETE cascade
);
--> statement-breakpoint
CREATE UNIQUE INDEX `credit_balances_user_id_unique` ON `credit_balances` (`user_id`);--> statement-breakpoint
CREATE TABLE `credit_grants` (
	`id` text PRIMARY KEY NOT NULL,
	`user_id` text NOT NULL,
	`source_type` text NOT NULL,
	`source_id` text NOT NULL,
	`original_amount` integer NOT NULL,
	`remaining_amount` integer NOT NULL,
	`refunded_amount` integer DEFAULT '0' NOT NULL,
	`status` text DEFAULT 'active' NOT NULL,
	`expires_at` integer,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`updated_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	FOREIGN KEY (`user_id`) REFERENCES `user`(`id`) ON UPDATE no action ON DELETE cascade
);
--> statement-breakpoint
CREATE UNIQUE INDEX `credit_grants_source_unique` ON `credit_grants` (`source_type`,`source_id`);--> statement-breakpoint
CREATE INDEX `credit_grants_user_source_remaining_idx` ON `credit_grants` (`user_id`,`source_type`,`remaining_amount`);--> statement-breakpoint
CREATE INDEX `credit_grants_user_status_expires_idx` ON `credit_grants` (`user_id`,`status`,`expires_at`);--> statement-breakpoint
CREATE TABLE `device_validations` (
	`id` text PRIMARY KEY NOT NULL,
	`license_key_id` text NOT NULL,
	`device_id` text NOT NULL,
	`device_name` text,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`last_validated_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	FOREIGN KEY (`license_key_id`) REFERENCES `account_keys`(`id`) ON UPDATE no action ON DELETE cascade
);
--> statement-breakpoint
CREATE UNIQUE INDEX `idx_device_license_device` ON `device_validations` (`license_key_id`,`device_id`);--> statement-breakpoint
CREATE INDEX `idx_device_validations_device_id` ON `device_validations` (`device_id`);--> statement-breakpoint
CREATE INDEX `idx_device_validations_last_validated` ON `device_validations` (`last_validated_at`);--> statement-breakpoint
CREATE TABLE `emails` (
	`id` text PRIMARY KEY NOT NULL,
	`email` text NOT NULL,
	`source` text,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL
);
--> statement-breakpoint
CREATE UNIQUE INDEX `emails_email_unique` ON `emails` (`email`);--> statement-breakpoint
CREATE TABLE `sent_emails` (
	`id` text PRIMARY KEY NOT NULL,
	`recipient` text NOT NULL,
	`email_type` text NOT NULL,
	`subject` text,
	`provider_message_id` text,
	`status` text NOT NULL,
	`error_message` text,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL
);
--> statement-breakpoint
CREATE INDEX `sent_emails_recipient_idx` ON `sent_emails` (`recipient`);--> statement-breakpoint
CREATE INDEX `sent_emails_created_at_idx` ON `sent_emails` (`created_at`);--> statement-breakpoint
CREATE TABLE `session` (
	`id` text PRIMARY KEY NOT NULL,
	`expires_at` integer NOT NULL,
	`token` text NOT NULL,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`updated_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`ip_address` text,
	`user_agent` text,
	`sign_in_method` text,
	`sign_in_license_id` text,
	`user_id` text NOT NULL,
	FOREIGN KEY (`user_id`) REFERENCES `user`(`id`) ON UPDATE no action ON DELETE cascade
);
--> statement-breakpoint
CREATE UNIQUE INDEX `session_token_unique` ON `session` (`token`);--> statement-breakpoint
CREATE INDEX `session_user_id_idx` ON `session` (`user_id`);--> statement-breakpoint
CREATE TABLE `stripe_processed_events` (
	`event_id` text PRIMARY KEY NOT NULL,
	`event_type` text NOT NULL,
	`stripe_object_id` text NOT NULL,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL
);
--> statement-breakpoint
CREATE UNIQUE INDEX `stripe_processed_events_object_id_unique` ON `stripe_processed_events` (`stripe_object_id`);--> statement-breakpoint
CREATE TABLE `stt_latency_samples` (
	`id` text PRIMARY KEY NOT NULL,
	`provider` text NOT NULL,
	`model` text,
	`fly_region` text NOT NULL,
	`audio_seconds` integer,
	`duration_bucket` text NOT NULL,
	`latency_ms` integer NOT NULL,
	`ok` integer NOT NULL,
	`failure_kind` text,
	`attempt` integer NOT NULL,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL
);
--> statement-breakpoint
CREATE INDEX `stt_latency_samples_agg_idx` ON `stt_latency_samples` (`duration_bucket`,`created_at`,`provider`,`fly_region`);--> statement-breakpoint
CREATE INDEX `stt_latency_samples_created_at_idx` ON `stt_latency_samples` (`created_at`);--> statement-breakpoint
CREATE TABLE `user` (
	`id` text PRIMARY KEY NOT NULL,
	`name` text NOT NULL,
	`email` text NOT NULL,
	`email_verified` integer DEFAULT false NOT NULL,
	`image` text,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`updated_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL,
	`role` text DEFAULT 'user'
);
--> statement-breakpoint
CREATE UNIQUE INDEX `user_email_unique` ON `user` (`email`);--> statement-breakpoint
CREATE TABLE `verification` (
	`id` text PRIMARY KEY NOT NULL,
	`identifier` text NOT NULL,
	`value` text NOT NULL,
	`expires_at` integer NOT NULL,
	`created_at` integer,
	`updated_at` integer
);
