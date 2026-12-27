"use client";

import { useEffect, useState } from "react";

/**
 * Flips true two frames after `loading` ends, so content paints at its
 * hidden or dimmed opacity first and a CSS transition has a start value.
 * Resets to false whenever `loading` turns true again. Content that is there
 * on the first render has nothing to fade in from, so it starts revealed
 * (#2993: Back to /older-versions). Shared by the
 * skeleton-reveal on /older-versions and the admin Devices table (#863).
 */
export function useRevealAfterLoad(loading: boolean): boolean {
  const [revealed, setRevealed] = useState(!loading);

  useEffect(() => {
    if (loading) {
      setRevealed(false);

      return;
    }
    let frame = requestAnimationFrame(() => {
      frame = requestAnimationFrame(() => setRevealed(true));
    });

    return () => cancelAnimationFrame(frame);
  }, [loading]);

  return revealed;
}
