CREATE TABLE `stripe_payment_reviews` (
	`stripe_session_id` text PRIMARY KEY NOT NULL,
	`reason` text NOT NULL,
	`amount_total` integer,
	`currency` text,
	`credit_amount` integer NOT NULL,
	`account_key_id` text,
	`key_hint` text,
	`alerted_at` integer,
	`created_at` integer DEFAULT (cast(unixepoch('subsec') * 1000 as integer)) NOT NULL
);
