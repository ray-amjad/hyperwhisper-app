import { useState, useEffect, useRef } from "react";
import { useNavigate, useSearchParams, useParams } from "react-router";
import { useTranslations } from "use-intl";

import {
  MagicLinkSentIcon,
  SignInBackdrop,
  SignInHeader,
} from "./SignInChrome";
import { useCardHeightTween } from "./useCardHeightTween";

import { authClient } from "@/src/lib/auth-client";
import { withoutAccountKeyParams } from "@/src/lib/account-key-redaction";
import { sanitizeReturnTo } from "@/src/lib/return-to";
import { reportClientError } from "@/lib/shared/report-client-error";
import { ErrorMessage } from "@/components/ui/ErrorMessage";
import { ErrorReveal, shake } from "@/components/ErrorReveal";
import { Spinner } from "@/components/ui/Spinner";
import { BTN_GLASS, BTN_LG, BTN_WHITE } from "@/components/landing/dusk";
import { INPUT, LABEL } from "@/components/landing/dusk-pages";

/**
 * The codes Better Auth's `/magic-link/verify` puts on `?error=` when the link
 * itself is dead: already used (by the user, or by an email scanner that opened
 * it first), expired, or never issued. Every other code it can send there is a
 * server-side failure, which gets the generic message.
 */
const DEAD_MAGIC_LINK_ERRORS = new Set(["INVALID_TOKEN", "EXPIRED_TOKEN"]);

/**
 * Better Auth's rate limiter sends the wait as whole seconds in `X-Retry-After`.
 * Anything that is not a positive number gets the message without a count.
 */
function parseRetryAfterHeader(header: string | null): number | null {
  const seconds = Math.ceil(Number(header));

  return header !== null && Number.isFinite(seconds) && seconds > 0
    ? seconds
    : null;
}

// Shared by every submit button: the Dusk white pill, full width.
const PRIMARY_CTA_CLASS_NAME = `${BTN_WHITE} ${BTN_LG} w-full disabled:cursor-not-allowed disabled:opacity-50`;

// "Use a Different Email": the dark glass pill.
const SECONDARY_CTA_CLASS_NAME = `${BTN_GLASS} ${BTN_LG} w-full`;

// "Back to home": a quiet text button under the card's actions.
const BACK_CLASS_NAME =
  "mx-auto block rounded px-2 py-1 text-sm text-[var(--dusk-mute)] transition-colors hover:text-white focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[var(--dusk-lav)]";

const FIELD_LABEL_CLASS_NAME = `mb-2 block text-start ${LABEL}`;
const FIELD_HELP_CLASS_NAME =
  "mt-2 text-start text-[12.5px] text-[var(--dusk-dim)]";

/**
 * User Sign-In form (client half of `page.tsx`).
 *
 * The one sign-in page, for customers and admins: an email address, and a magic
 * link from Better Auth. An Account Key does not sign in here; it is for the
 * apps.
 *
 * Note: Any email can sign in. Admin features are shown based on
 * email being in the admin allowlist (checked in layout/middleware).
 *
 * The "you are already signed in, go to the dashboard" decision deliberately
 * does NOT live here or in `workers/middleware/i18n.ts` — see `page.tsx`.
 */
export default function SignInClient() {
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  const params = useParams();
  const locale = typeof params.locale === "string" ? params.locale : "en";
  const t = useTranslations("signIn");

  // #2070: a magic link that failed to verify lands here with `?error=`, sent by
  // the `errorCallbackURL` below.
  const magicLinkErrorCode = searchParams.get("error");

  const [email, setEmail] = useState("");
  const [emailSubmitting, setEmailSubmitting] = useState(false);
  const [magicLinkSent, setMagicLinkSent] = useState(false);
  const [emailError, setEmailError] = useState<string | null>(null);
  const [magicLinkErrorDismissed, setMagicLinkErrorDismissed] = useState(false);

  const emailInput = useRef<HTMLInputElement>(null);

  const { card, rememberCardHeight } = useCardHeightTween(magicLinkSent);

  // Every failure sets a fresh message after the submit cleared the old one,
  // so each one shakes, even when the text repeats.
  useEffect(() => {
    if (emailError) shake(emailInput.current);
  }, [emailError]);

  const magicLinkError =
    magicLinkErrorCode && !magicLinkErrorDismissed
      ? DEAD_MAGIC_LINK_ERRORS.has(magicLinkErrorCode)
        ? t("magicLinkExpired")
        : t("magicLinkFailed")
      : null;

  function getCallbackURL() {
    const returnTo = searchParams.get("returnTo");

    return sanitizeReturnTo(returnTo, `/${locale}/user/dashboard`);
  }

  // Where Better Auth sends a link that fails to verify, with `error=<code>`
  // added. Without it the failure went to `callbackURL` (the dashboard), the
  // proxy bounced the signed-out visitor back here and dropped the query, and
  // the user saw a plain form (#2070). `returnTo` rides along so the new link
  // still lands where the first one would have.
  function getErrorCallbackURL(callbackURL: string) {
    const query = new URLSearchParams({ returnTo: callbackURL });

    return `/${locale}/user/sign-in?${query.toString()}`;
  }

  // Old bookmarks and links can still carry an Account Key. It opens nothing
  // here, but it is a credential: take it out of the address bar and the
  // browser history at once (#1897). `returnTo` stays, for getCallbackURL().
  useEffect(() => {
    const clean = withoutAccountKeyParams(window.location.href);

    if (clean === window.location.href) return;
    window.history.replaceState(window.history.state, "", clean);
  }, []);

  async function handleSendMagicLink(e?: React.FormEvent) {
    e?.preventDefault();
    setEmailError(null);
    // The dead link's message has done its job once a new link is asked for.
    setMagicLinkErrorDismissed(true);
    setEmailSubmitting(true);

    try {
      const callbackURL = getCallbackURL();
      let retryAfter: string | null = null;
      const { error: authError } = await authClient.signIn.magicLink(
        {
          email,
          callbackURL,
          errorCallbackURL: getErrorCallbackURL(callbackURL),
        },
        {
          onError: ({ response }) => {
            retryAfter = response.headers.get("X-Retry-After");
          },
        },
      );

      // Better Auth's rate limiter: say how long to wait (#2387). The limit per
      // address (`src/lib/sign-in-email-limit.ts`) has its own message, below.
      if (
        authError?.status === 429 &&
        authError.code !== "SIGN_IN_EMAIL_LIMIT"
      ) {
        const seconds = parseRetryAfterHeader(retryAfter);

        setEmailError(
          seconds === null
            ? t("tooManyAttemptsLater")
            : t("tooManyAttempts", { seconds }),
        );
      } else if (authError) {
        setEmailError(
          authError.message ?? "Failed to send magic link. Please try again.",
        );
      } else {
        if (!magicLinkSent) rememberCardHeight();
        setMagicLinkSent(true);
      }
    } catch (error) {
      // Never the email address: only the failure goes to the report.
      void reportClientError("sign_in.magic_link", error);
      setEmailError("An unexpected error occurred. Please try again.");
    } finally {
      setEmailSubmitting(false);
    }
  }

  // ONE banner, rendered in BOTH email branches — shared as a variable, so
  // there is one markup and not two.
  //
  // It used to live inline in the `!magicLinkSent` form branch only, and the
  // "Resend Magic Link" button is in the other branch. So a failed resend set
  // `emailError` while `magicLinkSent` stayed true: nothing rendered it, the
  // button reverted from "Sending...", and the screen still read "We sent a
  // magic link to {email}" — #736's exact symptom, surviving on a second entry
  // point. "Use a Different Email" then cleared the message in the same commit
  // that would have revealed its branch. That resend path is also the likeliest
  // place to meet a Resend rate limit, because reaching it at all requires a
  // send that already succeeded.
  // `role="alert"` because in the `magicLinkSent` branch this banner is the ONLY
  // thing that changes when a resend fails: the surrounding copy still reads
  // "Check your email and click the link to sign in", so without it a screen
  // reader announces nothing and the page says the opposite of what happened.
  // #760: `id="email-error"` is what the `#email` input's `aria-describedby`
  // points at. The banner renders in two branches, but only one of them is
  // mounted at a time, so the id is still unique on the page.
  const emailErrorBanner = emailError ? (
    <ErrorMessage id="email-error">{emailError}</ErrorMessage>
  ) : null;

  // #2070: shown above the email form on arrival from a link that failed to
  // verify. `role="alert"` like the banner above, and `aria-describedby` on
  // `#email` points at it while it shows, since the field is where the fix is.
  const magicLinkErrorBanner = magicLinkError ? (
    <ErrorMessage id="magic-link-error">{magicLinkError}</ErrorMessage>
  ) : null;

  return (
    <main className="relative isolate flex min-h-[100svh] items-center justify-center overflow-hidden bg-[var(--dusk-night)] px-4 py-12 text-[var(--dusk-ink)]">
      <SignInBackdrop />
      {/* The entrance is CSS (`dusk-enter`), on a wrapper so it never fights
          the card's own height tween; Reduce motion turns it off. */}
      <div className="dusk-enter w-full max-w-[420px]">
        <div
          ref={card}
          className="t-resize overflow-clip rounded-[22px] border border-white/[.14] bg-[rgba(10,12,28,.62)] p-6 text-center shadow-[0_40px_100px_rgba(0,0,0,.45)] backdrop-blur-[22px] sm:p-9"
        >
          <SignInHeader />

          {!magicLinkSent ? (
            <form className="space-y-6" onSubmit={handleSendMagicLink}>
              {magicLinkErrorBanner}
              <ErrorReveal gap="pb-6">{emailErrorBanner}</ErrorReveal>

              <div>
                <label className={FIELD_LABEL_CLASS_NAME} htmlFor="email">
                  Email address
                </label>
                <input
                  ref={emailInput}
                  required
                  aria-describedby={
                    emailError
                      ? "email-error"
                      : magicLinkError
                        ? "magic-link-error"
                        : undefined
                  }
                  aria-invalid={emailError ? true : undefined}
                  autoComplete="email"
                  className={`t-input ${INPUT} text-start`}
                  id="email"
                  placeholder="your@email.com"
                  type="email"
                  value={email}
                  onChange={(e) => setEmail(e.target.value)}
                />
                <p className={FIELD_HELP_CLASS_NAME}>
                  Use the same email you used to purchase your license
                </p>
              </div>

              <div className="space-y-3">
                <button
                  className={PRIMARY_CTA_CLASS_NAME}
                  disabled={emailSubmitting}
                  type="submit"
                >
                  {emailSubmitting ? (
                    <span className="flex items-center justify-center gap-2">
                      <Spinner className="h-5 w-5" />
                      Sending...
                    </span>
                  ) : (
                    "Send Magic Link"
                  )}
                </button>

                <button
                  className={BACK_CLASS_NAME}
                  type="button"
                  onClick={() => navigate(`/${locale}`)}
                >
                  Back to home
                </button>
              </div>
            </form>
          ) : (
            // Magic Link Sent confirmation
            <div className="space-y-6">
              <div className="text-center">
                <div className="mb-4">
                  <MagicLinkSentIcon />
                </div>
                <p className="mb-1 text-[var(--dusk-ink)]">
                  We sent a magic link to
                </p>
                <p className="mb-4 font-semibold text-white [overflow-wrap:anywhere]">
                  {email}
                </p>
                <p className="text-sm text-[var(--dusk-mute)]">
                  Check your email and click the link to sign in. The link will
                  expire in 10 minutes.
                </p>
              </div>

              {/* Above the button that produced it, not above the "we sent
              a magic link" text: the earlier send really did succeed,
              and it is this resend that just failed. */}
              <div className="space-y-3">
                <ErrorReveal gap="pb-3">{emailErrorBanner}</ErrorReveal>

                <button
                  className={PRIMARY_CTA_CLASS_NAME}
                  disabled={emailSubmitting}
                  type="button"
                  onClick={() => handleSendMagicLink()}
                >
                  {emailSubmitting ? "Sending..." : "Resend Magic Link"}
                </button>

                <button
                  className={SECONDARY_CTA_CLASS_NAME}
                  type="button"
                  onClick={() => {
                    rememberCardHeight();
                    setMagicLinkSent(false);
                    setEmailError(null);
                  }}
                >
                  Use a Different Email
                </button>
              </div>
            </div>
          )}
        </div>
      </div>
    </main>
  );
}
