import { useLayoutEffect, useRef } from "react";

export function useCardHeightTween(trigger: unknown) {
  // #752: the card tweens between the email form and the "we sent a magic
  // link" panel instead of changing height in one frame. The height is read
  // just before the swap; after it, the layout effect pins the card at that
  // height, then sets the new one, and `.t-resize` tweens between the two.
  // The pin comes off when the tween ends, so later changes (an error banner
  // in the panel) size the card as before.
  const card = useRef<HTMLDivElement>(null);
  const cardHeightBeforeSwap = useRef<number | null>(null);

  function rememberCardHeight() {
    cardHeightBeforeSwap.current = card.current?.offsetHeight ?? null;
  }

  useLayoutEffect(() => {
    const box = card.current;
    const from = cardHeightBeforeSwap.current;

    cardHeightBeforeSwap.current = null;
    if (!box || from === null) return;
    const to = box.offsetHeight;

    if (to === from) return;
    box.style.height = `${from}px`;
    void box.offsetHeight;
    box.style.height = `${to}px`;

    const unpin = () => {
      window.clearTimeout(timer);
      box.removeEventListener("transitionend", onEnd);
      box.style.height = "";
    };
    // Children's transitions bubble here too; only the card's own counts.
    const onEnd = (event: TransitionEvent) => {
      if (event.target === box && event.propertyName === "height") unpin();
    };
    // A transition that never runs (reduced motion) fires no transitionend.
    const timer = window.setTimeout(unpin, 400);

    box.addEventListener("transitionend", onEnd);
    // No cleanup: Strict Mode's dev-only re-run would unpin the card before
    // the tween ran. The timer bounds the pin either way.
  }, [trigger]);

  return { card, rememberCardHeight };
}
