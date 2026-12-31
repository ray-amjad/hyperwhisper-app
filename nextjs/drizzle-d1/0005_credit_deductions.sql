CREATE TABLE `credit_deductions` (
	`key_hash` text PRIMARY KEY NOT NULL,
	`account_key_id` text NOT NULL,
	`amount` integer NOT NULL,
	`deducted` integer NOT NULL,
	`remaining` integer,
	`created_at` integer NOT NULL
);
