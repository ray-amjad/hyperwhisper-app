/**
 * Credits as D1 stores them: an integer number of hundredths. The conversion
 * rounds half away from zero on the DECIMAL text, as numeric(20,2) does, never
 * through a binary multiply (1.005 * 100 is 100.49999999999999).
 */
export function toHundredths(value: string | number): number {
  const text = String(value).trim();
  const plain = /e/i.test(text) ? Number(text).toFixed(20) : text;
  const match = /^([+-]?)(\d*)(?:\.(\d*))?$/.exec(plain);

  if (!match || (!match[2] && !match[3])) {
    throw new Error("Not a credit amount");
  }
  const fraction = (match[3] ?? "").padEnd(3, "0");
  const whole =
    Number(match[2] || "0") * 100 +
    Number(fraction.slice(0, 2)) +
    (fraction[2] >= "5" ? 1 : 0);

  if (!Number.isSafeInteger(whole)) throw new Error("Credit amount too large");

  return match[1] === "-" && whole !== 0 ? -whole : whole;
}

/** The text numeric(20,2) reads back as: always two decimals. */
export function fromHundredths(value: number): string {
  return (value / 100).toFixed(2);
}
