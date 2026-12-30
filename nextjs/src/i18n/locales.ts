// #1377: the codes live in locale-codes.mjs to share them with the redirect rules.
import { localeCodes } from "./locale-codes.mjs";

export const locales = localeCodes;

export type Locale = (typeof locales)[number];

export const defaultLocale: Locale = "en";

export const localeLabels: Record<Locale, string> = {
  en: "English",
  ja: "日本語",
  es: "Español",
  zh: "中文 (简体)",
  de: "Deutsch",
  fr: "Français",
  ko: "한국어",
  "zh-Hant": "中文 (繁體)",
  it: "Italiano",
  nl: "Nederlands",
  pt: "Português",
  ar: "العربية",
  sv: "Svenska",
  da: "Dansk",
  nb: "Norsk Bokmål",
  fi: "Suomi",
  he: "עברית",
  pl: "Polski",
  cs: "Čeština",
  tr: "Türkçe",
  el: "Ελληνικά",
  ro: "Română",
  hu: "Magyar",
  sk: "Slovenčina",
  bg: "Български",
  hr: "Hrvatski",
  sl: "Slovenščina",
  sr: "Српски",
  lt: "Lietuvių",
  lv: "Latviešu",
  et: "Eesti",
  is: "Íslenska",
  ca: "Català",
  ru: "Русский",
  uk: "Українська",
  th: "ไทย",
  ms: "Bahasa Melayu",
  id: "Bahasa Indonesia",
  vi: "Tiếng Việt",
  hi: "हिन्दी",
};

export type LocaleDirection = "rtl" | "ltr";

// Exhaustive over Locale on purpose, and deliberately not a short list of the
// right-to-left tags. Direction cannot be derived from a language tag, so a
// human has to classify each locale; keying this by Locale makes
// `tsc --noEmit` fail until whoever adds a locale to `locales` states its
// direction, instead of silently shipping "ltr" for a new Arabic-script tag.
export const localeDirections: Record<Locale, LocaleDirection> = {
  en: "ltr",
  ja: "ltr",
  es: "ltr",
  zh: "ltr",
  de: "ltr",
  fr: "ltr",
  ko: "ltr",
  "zh-Hant": "ltr",
  it: "ltr",
  nl: "ltr",
  pt: "ltr",
  ar: "rtl",
  sv: "ltr",
  da: "ltr",
  nb: "ltr",
  fi: "ltr",
  he: "rtl",
  pl: "ltr",
  cs: "ltr",
  tr: "ltr",
  el: "ltr",
  ro: "ltr",
  hu: "ltr",
  sk: "ltr",
  bg: "ltr",
  hr: "ltr",
  sl: "ltr",
  sr: "ltr",
  lt: "ltr",
  lv: "ltr",
  et: "ltr",
  is: "ltr",
  ca: "ltr",
  ru: "ltr",
  uk: "ltr",
  th: "ltr",
  ms: "ltr",
  id: "ltr",
  vi: "ltr",
  hi: "ltr",
};

// #2004: exhaustive over Locale on purpose, like localeDirections. The Open
// Graph locale is language_COUNTRY, and the country cannot be derived from the
// language code (`ko` is Korea KR, `et` is Estonia EE, not Ethiopia), so a
// human names each one; a new locale fails `tsc --noEmit` until it is listed.
// pt_PT, nb_NO, zh_TW and es_ES are deliberate. ar_AR is Facebook's own code.
const openGraphLocales: Record<Locale, string> = {
  en: "en_US",
  ja: "ja_JP",
  es: "es_ES",
  zh: "zh_CN",
  de: "de_DE",
  fr: "fr_FR",
  ko: "ko_KR",
  "zh-Hant": "zh_TW",
  it: "it_IT",
  nl: "nl_NL",
  pt: "pt_PT",
  ar: "ar_AR",
  sv: "sv_SE",
  da: "da_DK",
  nb: "nb_NO",
  fi: "fi_FI",
  he: "he_IL",
  pl: "pl_PL",
  cs: "cs_CZ",
  tr: "tr_TR",
  el: "el_GR",
  ro: "ro_RO",
  hu: "hu_HU",
  sk: "sk_SK",
  bg: "bg_BG",
  hr: "hr_HR",
  sl: "sl_SI",
  sr: "sr_RS",
  lt: "lt_LT",
  lv: "lv_LV",
  et: "et_EE",
  is: "is_IS",
  ca: "ca_ES",
  ru: "ru_RU",
  uk: "uk_UA",
  th: "th_TH",
  ms: "ms_MY",
  id: "id_ID",
  vi: "vi_VN",
  hi: "hi_IN",
};

const localeSet = new Set<string>(locales);

export function isSupportedLocale(locale: string): locale is Locale {
  return localeSet.has(locale);
}

// Takes a plain string, not a Locale: the root layout reads the locale off a
// request header and falls back to "en", so the value is untrusted at the call
// site. An unrecognised value reads left-to-right, like the rest of the web.
export function localeDirection(locale: string): LocaleDirection {
  return isSupportedLocale(locale) ? localeDirections[locale] : "ltr";
}

// Writes both attributes together so a client-side locale switch cannot leave
// one of them stale. Typed structurally so a test can pass a plain object.
export function applyHtmlLocaleAttributes(
  element: { lang: string; dir: string },
  locale: string,
): void {
  element.lang = locale;
  element.dir = localeDirection(locale);
}

export function buildAlternateLanguageMap(baseUrl: string, path: string) {
  const normalizedPath = path.startsWith("/") || path === "" ? path : `/${path}`;
  const map: Record<string, string> = {};

  for (const locale of locales) {
    map[locale] = `${baseUrl}/${locale}${normalizedPath}`;
  }

  return map;
}

export function toOpenGraphLocale(locale: string): string {
  return isSupportedLocale(locale) ? openGraphLocales[locale] : "en_US";
}
