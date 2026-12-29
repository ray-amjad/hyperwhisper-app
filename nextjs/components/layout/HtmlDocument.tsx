import { type ReactNode, useEffect } from "react";
import { Links, ScrollRestoration, Scripts } from "react-router";

import { localeDirection } from "@/src/i18n/locales";

type Props = {
  locale?: string;
  head: ReactNode;
  children: ReactNode;
  /** Classes for <body>. The locale layout passes the font variable here because HeroUI modals
   * portal straight into <body> and would otherwise fall back to the system font. */
  bodyClassName?: string;
};

// The single <html>/<body> shell, rendered by app/[locale]/layout.tsx with the
// locale from its params. It used to live in app/layout.tsx and read the locale
// from the proxy's x-next-intl-locale header, and that headers() call made every
// route in the app dynamic (#843).
// The site is dark-only, so "dark" is in the server markup: with JavaScript off the next-themes
// script never runs, and without the class the white text lands on a light page (#1151).
//
// The open-source banner's dismissal lives in localStorage, which the server cannot read. This
// blocking script marks <html> before first paint, and globals.css hides the banner from that
// mark, so a visitor who dismissed it never sees it flash in and the header never jumps 48px
// (#849). It reads no cookie or header, so every route stays static (#843).
const BANNER_DISMISSED_SCRIPT = `try{if(localStorage.getItem("os-banner-dismissed")==="1")document.documentElement.dataset.osBanner="dismissed"}catch(e){}`;

export default function HtmlDocument({ locale, children, bodyClassName, head }: Props) {
  return (
    <html
      suppressHydrationWarning
      className="dark"
      dir={locale && localeDirection(locale)}
      lang={locale}
    >
      <head>
        {head}
        <Links />
        <script dangerouslySetInnerHTML={{ __html: BANNER_DISMISSED_SCRIPT }} />
      </head>
      <body className={bodyClassName}>
        {children}
        <LazyEmbed />
        <ScrollRestoration />
        <Scripts />
      </body>
    </html>
  );
}

// Preserve lazyOnload timing and the queue for calls before the embed loads.
function LazyEmbed() {
  useEffect(() => {
    let disposed = false;
    function load() {
      if (disposed || document.getElementById("agentstack-init")) return;
      const init = document.createElement("script");
      init.id = "agentstack-init";
      init.text = `window.agentstack=new Proxy({_q:[]},{get(t,p){if(p==='_q')return t._q;return(...a)=>t._q.push([p,...a]);}});`;
      const embed = document.createElement("script");
      embed.dataset.agentId = "u0r4QjKQFA1O";
      embed.src = "https://www.agentstack.build/embed.js";
      document.body.appendChild(init);
      document.body.appendChild(embed);
    }
    function idle() {
      if ("requestIdleCallback" in window) requestIdleCallback(load);
      else setTimeout(load, 1);
    }
    if (document.readyState === "complete") idle();
    else window.addEventListener("load", idle, {once:true});
    return () => { disposed = true; window.removeEventListener("load",idle); };
  },[]);
  return null;
}
