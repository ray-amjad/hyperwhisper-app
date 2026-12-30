CREATE TABLE "stripe_payment_reviews" (
	"stripe_session_id" text PRIMARY KEY NOT NULL,
	"reason" text NOT NULL,
	"amount_total" integer,
	"currency" text,
	"credit_amount" integer NOT NULL,
	"account_key_id" text,
	"key_hint" text,
	"alerted_at" timestamp with time zone,
	"created_at" timestamp with time zone DEFAULT now() NOT NULL
);
