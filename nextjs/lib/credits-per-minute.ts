/**
 * Credits per minute of audio, for turning a credit balance into minutes.
 *
 * ONE rate for every page that converts credits and minutes: the customer
 * dashboard (`src/lib/portal/customer.ts`) and the admin Customers page
 * (`app/routes/portal/authenticated/customers/CustomersClient.tsx`), so an
 * admin and the customer see the same minutes for the same balance (#1657).
 *
 * Use the app default, ElevenLabs Scribe v2, without vocabulary or cleanup.
 * The Cloud constant in hyperwhisper-cloud/src/lib/constants.ts uses the
 * same base rate. tests/credits-per-minute.test.ts checks both copies.
 *
 * No imports: a client component imports this file.
 */
export const CREDITS_PER_MINUTE = 9.83;
