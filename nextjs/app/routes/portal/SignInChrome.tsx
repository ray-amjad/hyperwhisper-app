import { SKIES } from "@/components/landing/DuskPage";

export function SignInBackdrop() {
  return (
    <>
      {/* The homepage's dusk sky behind the card. Absolutely placed, so the
          card's position never depends on the image arriving. */}
      <div aria-hidden="true" className="absolute inset-0 -z-20">
        <img
          alt=""
          className="h-full w-full object-cover object-[center_60%] opacity-90"
          decoding="async"
          fetchPriority="high"
          sizes="100vw"
          src={SKIES.dusk.src}
          srcSet={SKIES.dusk.srcSet}
        />
      </div>
      <div
        aria-hidden="true"
        className="absolute inset-0 -z-10 bg-[rgba(5,6,13,.25)]"
      />
    </>
  );
}

export function SignInHeader() {
  return (
    <div className="mb-6 text-center">
      <img
        alt=""
        className="mx-auto size-14 rounded-[15px] shadow-[0_0_0_1px_rgba(255,255,255,.1),0_10px_30px_rgba(0,0,0,.5)]"
        height={56}
        src="/icon/256.png"
        width={56}
      />
      <h1 className="mt-4 text-[28px] font-semibold tracking-[-0.8px] text-white">
        HyperWhisper
      </h1>
      <p className="mt-1.5 text-[15px] text-[var(--dusk-mute)]">
        Sign in to view your licenses and credits
      </p>
    </div>
  );
}

export function MagicLinkSentIcon() {
  /* #752: the one success moment on the page. The icon
  fades and rotates up out of a blur while its stroke
  draws (.t-success-check); pathLength="1" lets the
  dash length be 1 whatever the path's real length. */
  return (
    <svg
      className="t-success-check mx-auto h-12 w-12 text-[var(--dusk-lav)]"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.5}
      viewBox="0 0 24 24"
    >
      <path
        d="M21.75 6.75v10.5a2.25 2.25 0 01-2.25 2.25h-15a2.25 2.25 0 01-2.25-2.25V6.75m19.5 0A2.25 2.25 0 0019.5 4.5h-15a2.25 2.25 0 00-2.25 2.25m19.5 0v.243a2.25 2.25 0 01-1.07 1.916l-7.5 4.615a2.25 2.25 0 01-2.36 0L3.32 8.91a2.25 2.25 0 01-1.07-1.916V6.75"
        pathLength={1}
        strokeLinecap="round"
        strokeLinejoin="round"
      />
    </svg>
  );
}
