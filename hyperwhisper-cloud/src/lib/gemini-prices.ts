// GEMINI PRICES SHARED BY BOTH REGISTRIES
// Google prices a Gemini model once, but two registries bill it: the STT rows
// in stt-models.ts (audio sent to :generateContent) and the /post-process rows
// in llm-models.ts (text chat). Each price both of them bill lives here, once,
// so a price change is one edit and the two cannot disagree. A leaf module:
// it imports nothing, so either registry can read it.
//
// USD per token, Standard paid tier, per-1M ÷ 1e6.
// Ref: https://ai.google.dev/gemini-api/docs/pricing

const M = 1_000_000;

export interface GeminiTokenPrice {
  /** Text input (the STT instruction + vocabulary prompt; the whole chat prompt). */
  textInputPerToken: number;
  /** Audio input. Flash 2.5 models bill it above text; 3.x lists one input price. */
  audioInputPerToken: number;
  outputPerToken: number;
}

// #1019. Google lists ONE input price for 3.8 Flash (audio included):
// $1.50/$7.50 since 2027-01-01, when the introductory $0.75/$3.75 ended.
// When it changes, update this price AND pricePerMInput / pricePerMOutput on the
// gemini-3.8-flash row in cloud-pp-catalog.json, the STT reservation in
// stt-models.ts and creditsPerMinute in cloud-stt-catalog.json together.
export const GEMINI_3_8_FLASH_PRICE: GeminiTokenPrice = {
  textInputPerToken: 1.50 / M, audioInputPerToken: 1.50 / M, outputPerToken: 7.50 / M,
};

// STT only since 2026-12-17: 2.5 Flash Lite left the /post-process lineup, so
// llm-models.ts no longer reads this price; the stt-models.ts row still does.
export const GEMINI_2_5_FLASH_LITE_PRICE: GeminiTokenPrice = {
  textInputPerToken: 0.10 / M, audioInputPerToken: 0.30 / M, outputPerToken: 0.40 / M,
};
