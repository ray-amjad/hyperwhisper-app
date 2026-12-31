import {
  Navbar as HeroUINavbar,
  NavbarContent,
  NavbarMenu,
  NavbarMenuToggle,
  NavbarBrand,
  NavbarItem,
  NavbarMenuItem,
} from "@heroui/navbar";
import clsx from "clsx";
import { Github } from "lucide-react";
import { Link as RouterLink } from "react-router";
import { useTranslations } from "use-intl";
import {
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type ComponentProps,
  type CSSProperties,
} from "react";

import { DownloadCta, downloadPath } from "@/components/landing/DownloadCta";
import { BTN_WHITE } from "@/components/landing/dusk";
import { Link as LocaleLink } from "@/src/i18n/navigation";
import { useDownloadModal } from "@/contexts/DownloadModalContext";
import { LanguageSwitcher } from "@/components/language-switcher";
import { useSiteHref } from "@/src/i18n/use-site-href";

const SOLID_BAR =
  "border-[var(--dusk-line)] bg-[rgba(5,6,13,.72)] backdrop-blur-[16px]";
const CLEAR_BAR = "border-transparent bg-transparent";
const SKY_TOP =
  "group-has-[[data-dusk-hero]]/site:border-transparent group-has-[[data-dusk-hero]]/site:bg-transparent group-has-[[data-dusk-hero]]/site:backdrop-blur-none";

const NAV_LINK =
  "rounded text-[14.5px] text-white/[.78] transition-colors hover:text-white focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[var(--dusk-lav)]";

/**
 * A link whose href already has its locale. A page opens inside the app, so
 * Back finds the page it left as it was (#3301). A section link stays a native
 * <a>: client-side routing breaks anchor scrolling.
 */
function SiteLink({
  href,
  children,
  ...props
}: ComponentProps<"a"> & { href: string }) {
  return href.includes("#") ? (
    <a href={href} {...props}>
      {children}
    </a>
  ) : (
    <RouterLink to={href} {...props}>
      {children}
    </RouterLink>
  );
}

/**
 * The site navbar. `overlay` (the homepage) lays it over the hero sky:
 * transparent until the page scrolls 40px or the menu opens, then the same
 * solid dusk bar every other page shows from the start.
 *
 * A sub-page that opens on a Dusk sky band (PageHero's `data-dusk-hero`) gets
 * the same behaviour without a prop: while the bar is at the top, SKY_TOP's
 * `:has()` variant on LayoutWrapper's `group/site` clears the solid bar. It is
 * CSS, so the server HTML is already transparent over the sky, and a page
 * with no sky band keeps the solid bar.
 */
export const Navbar = ({ overlay = false }: { overlay?: boolean }) => {
  const { openModal } = useDownloadModal();
  const t = useTranslations("navbar");
  /*
    #1170: on an English-only page (/en/latency, /en/choosing-a-model,
    /en/blog) useLocale() is "en" for every visitor, and /en#features is an
    ordinary page that writes NEXT_LOCALE=en. There, after hydration, the home
    and section links follow the saved NEXT_LOCALE, and stay /en with none
    (see siteHref).
  */
  const { nativeLinks, siteHref } = useSiteHref();
  /*
    The menu is controlled here because nothing else closes it. HeroUI closes it
    only from the toggle and from its own resize observer, so a tap on a menu
    item left the full-screen overlay up — and HeroUI's usePreventScroll keeps
    document.documentElement at overflow:hidden for as long as it is open.
  */
  const [isMenuOpen, setIsMenuOpen] = useState(false);
  const closeMenu = () => setIsMenuOpen(false);

  /*
    Escape closes the open menu, as it does any overlay, and hands focus back
    to the toggle that opened it so a keyboard user is not left on a control
    that just disappeared. HeroUI's menu has no Escape handling of its own.
  */
  const navRef = useRef<HTMLElement>(null);

  useEffect(() => {
    if (!isMenuOpen) return;
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      setIsMenuOpen(false);
      navRef.current
        ?.querySelector<HTMLButtonElement>("button[data-hw-menu-toggle]")
        ?.focus();
    };

    document.addEventListener("keydown", onKeyDown);

    return () => document.removeEventListener("keydown", onKeyDown);
  }, [isMenuOpen]);

  const [scrolled, setScrolled] = useState(false);

  // Every page listens: whether a sub-page has a sky band to clear the bar
  // over is decided in CSS (SKY_TOP), so the navbar cannot know it here.
  useEffect(() => {
    const onScroll = () => setScrolled(window.scrollY > 40);

    onScroll();
    window.addEventListener("scroll", onScroll, { passive: true });

    return () => window.removeEventListener("scroll", onScroll);
  }, []);

  const atTop = !scrolled && !isMenuOpen;

  /*
    HeroUI pins the open menu at `top: var(--navbar-height)` (64px) and sizes it
    `100vh - var(--navbar-height)`, which is right only when the navbar is the
    first 64px of the viewport. The "Now open source" banner sits above it in the
    sticky header, so the navbar ends at 112px and its row covered the first menu
    item (#1139); a navbar that wraps at a large text size ends lower still. So,
    while the menu is open, the menu's own --navbar-height is the navbar's real
    bottom edge. It is re-measured when the navbar or the header around it
    resizes: a dismissed banner shrinks the header and moves the navbar up.
  */
  const [menuTop, setMenuTop] = useState<number | null>(null);

  useLayoutEffect(() => {
    const nav = navRef.current;

    if (!isMenuOpen || !nav) return;
    const measure = () => setMenuTop(nav.getBoundingClientRect().bottom);

    measure();
    const observer = new ResizeObserver(measure);

    observer.observe(nav);
    if (nav.parentElement) observer.observe(nav.parentElement);
    window.addEventListener("resize", measure);

    return () => {
      observer.disconnect();
      window.removeEventListener("resize", measure);
    };
  }, [isMenuOpen]);

  /*
    The latency and model-chooser pages are English-only — they 404 on every
    other locale — so their hrefs are the absolute /en/... and they are rendered
    with SiteLink, never LocaleLink (which would prefix them into
    /ja/en/latency). Labels are hardcoded for the same reason: the page each one
    opens is English either way.
  */
  const latencyItem = { label: "Latency", href: "/en/latency", raw: true };
  const chooseModelItem = {
    label: "Choose a model",
    href: "/en/choosing-a-model",
    raw: true,
  };

  const navItems = [
    { label: t("features"), href: siteHref("/#features") },
    { label: t("modes"), href: siteHref("/#modes") },
    { label: t("cloud"), href: siteHref("/#cloud") },
    { label: t("linux"), href: siteHref("/linux") },
    chooseModelItem,
    latencyItem,
    { label: t("faq"), href: siteHref("/#faq") },
  ];

  const navMenuItems = [
    { label: t("features"), href: siteHref("/#features") },
    { label: t("modes"), href: siteHref("/#modes") },
    { label: t("cloud"), href: siteHref("/#cloud") },
    // A LocaleLink would prefix "en" back onto an English-only page's link.
    nativeLinks
      ? { label: t("linux"), href: siteHref("/linux"), raw: true }
      : { label: t("linux"), href: "/linux" },
    chooseModelItem,
    latencyItem,
    { label: t("faq"), href: siteHref("/#faq") },
    // A LocaleLink would prefix "en" back onto an English-only page's link.
    nativeLinks
      ? { label: t("support"), href: siteHref("/support"), raw: true }
      : { label: t("support"), href: "/support" },
  ];

  const brandClassName =
    "flex justify-start items-center gap-2.5 rounded-lg focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-[var(--dusk-lav)]";
  const brand = (
    <>
      <img
        alt="HyperWhisper Logo"
        className="size-[30px] rounded-lg"
        height={30}
        src="/icon/128.png"
        width={30}
      />
      <p className="text-[17px] font-semibold text-white">HyperWhisper</p>
    </>
  );

  return (
    <HeroUINavbar
      ref={navRef}
      className={clsx(
        "border-b transition-[background-color,border-color] duration-300 ease-out",
        overlay && atTop ? CLEAR_BAR : SOLID_BAR,
        !overlay && atTop && SKY_TOP,
      )}
      /*
        HeroUI's navbar wrapper is `flex-nowrap` with a fixed `h-[var(--navbar-height)]`, so at a
        200% text resize nothing wraps and nothing shrinks: the bar overflowed the viewport by
        277px, the word mark collided with the first link, and the Download button was pushed off
        the screen (WCAG 2.1 SC 1.4.4). Letting the wrapper wrap and grow keeps every control on
        screen. At the normal text size the content still fits on one row, so the bar is unchanged.
      */
      classNames={{
        base: "h-auto",
        // `min-h` keeps the normal-size bar at its usual --navbar-height; `h-auto` alone
        // shrank it to its content and made the bar 16px shorter on every page.
        wrapper:
          "flex-wrap h-auto min-h-[var(--navbar-height)] max-w-[1340px] gap-y-2 py-2 px-6 md:px-8",
      }}
      height="72px"
      isBlurred={false}
      isMenuOpen={isMenuOpen}
      maxWidth="full"
      position="static"
      /*
        No scroll lock while the menu is open. HeroUI's lock puts overflow:hidden
        on <html>, so a browser with classic scrollbars (Safari with "always show
        scroll bars", WebKit on Linux) loses its scrollbar and the fixed navbar
        re-lays out wider on the next layout. HeroUI closes the menu on any
        navbar width change, so the globe tap that opened the language list
        shut the menu instead. The menu is a full-screen overlay that scrolls
        itself (overscroll-contain below), so the page behind it stays put.
      */
      shouldBlockScroll={false}
      onMenuOpenChange={setIsMenuOpen}
    >
      {/*
        HeroUI gives this content `flex-basis: 0`, so the word mark's box could end up narrower
        than the word mark itself and the text was painted over the first nav link at a large
        text size. `min-w-fit` stops the box shrinking below its own content; it changes nothing
        at the normal text size, where the box is already wider than the text.
      */}
      <NavbarContent
        className="basis-1/5 sm:basis-full min-w-fit"
        justify="start"
      >
        <NavbarBrand as="li" className="gap-3 max-w-fit">
          {nativeLinks ? (
            <SiteLink className={brandClassName} href={siteHref("/")}>
              {brand}
            </SiteLink>
          ) : (
            <LocaleLink className={brandClassName} href="/">
              {brand}
            </LocaleLink>
          )}
        </NavbarBrand>
      </NavbarContent>

      {/* The leading "/" of /#features and the like opens the home page first
          when on another page. */}
      {/*
        NavbarContent already renders a <ul>, so the links are its <li>s directly. A <ul> nested
        here made the outer list hold one <ul> and no items, and a screen reader announced the
        main navigation as an empty list (axe `list`, #866). The wrapper's `flex-wrap gap-8`
        lives on NavbarContent now; HeroUI merges className with tailwind-merge, so `gap-8`
        replaces the slot's own `gap-4` and `flex-wrap` its `flex-nowrap`.
      */}
      <NavbarContent
        className="hidden lg:flex flex-wrap gap-[30px]"
        justify="center"
      >
        {navItems.map((item) => (
          <NavbarItem key={item.href}>
            {/* One transition property and its own focus ring, so the
                colour hover never snaps (#848) and a keyboard user sees
                where they are (a plain link has no HeroUI focus ring). */}
            <SiteLink className={NAV_LINK} href={item.href}>
              {item.label}
            </SiteLink>
          </NavbarItem>
        ))}
      </NavbarContent>

      <NavbarContent
        className="hidden sm:flex basis-1/5 sm:basis-full gap-3.5"
        justify="end"
      >
        <NavbarItem className="hidden sm:flex">
          <LanguageSwitcher />
        </NavbarItem>
        <NavbarItem className="hidden sm:flex">
          <a
            aria-label={t("githubAria")}
            className={`${NAV_LINK} flex items-center gap-1.5 text-[13.5px]`}
            href="https://github.com/ray-amjad/hyperwhisper-app"
            rel="noopener noreferrer"
            target="_blank"
          >
            <Github aria-hidden="true" className="size-[18px]" />
            <span aria-hidden="true">GitHub</span>
          </a>
        </NavbarItem>
        <NavbarItem className="hidden md:flex">
          <DownloadCta
            className={`${BTN_WHITE} px-[18px] py-2.5 text-sm`}
            cta="header"
            href={siteHref(downloadPath())}
            onOpen={openModal}
          >
            {t("download")}
          </DownloadCta>
        </NavbarItem>
      </NavbarContent>

      {/*
        NavbarContent renders a <ul>, so the toggle sits in a NavbarItem (an <li>); a bare
        <button> here was a list with no items (axe `list`, #866). The li needs no classes: the
        toggle measured the same box (x, y, width, height) with the li as without it.

        HeroUI's toggle is `w-6 h-full`, but the wrapper above is `h-auto`, so `h-full` resolved
        against a list with no content of its own and the button was 24x2 px: a tap 8 px off the
        icon missed it (#1140, WCAG 2.2 SC 2.5.8). `size-12` gives it the wrapper's whole 48 px
        content row; `-mr-3` takes back the extra width so the icon stays where it was.
      */}
      <NavbarContent className="lg:hidden pl-4 grow-0!" justify="end">
        <NavbarItem>
          <NavbarMenuToggle
            className="text-white/80 size-12 -mr-3"
            data-hw-menu-toggle=""
          />
        </NavbarItem>
      </NavbarContent>

      {/*
        NavbarMenu renders the overlay as a <ul> that is already `flex flex-col gap-2`, so the
        menu items are its <li>s directly; a <div> wrapping them made the open menu a list whose
        only child was a div (axe `list`, #866). The div's `mx-4 mt-2` is folded into the
        menu's own `px-6 pt-2` as padding (24+16 = px-10, 8+8 = pt-4). It is not added as margin:
        the menu is a fixed, full-width `w-screen` overlay, and a margin would shift and overflow it.
      */}
      <NavbarMenu
        className="bg-[rgba(5,6,13,.97)] backdrop-blur-[16px] px-10 pt-4 overscroll-contain"
        style={
          menuTop === null
            ? undefined
            : ({ "--navbar-height": `${menuTop}px` } as CSSProperties)
        }
      >
        {/* SiteLink for sections and already-localed hrefs, LocaleLink for page routes */}
        {navMenuItems.map((item, index) => (
          <NavbarMenuItem key={`${item}-${index}`}>
            {item.href.includes("#") || "raw" in item ? (
              <SiteLink
                className="text-white/80 hover:text-white transition-colors text-lg"
                href={item.href}
                onClick={closeMenu}
              >
                {item.label}
              </SiteLink>
            ) : (
              <LocaleLink
                className="text-white/80 hover:text-white transition-colors text-lg"
                href={item.href}
                onClick={closeMenu}
              >
                {item.label}
              </LocaleLink>
            )}
          </NavbarMenuItem>
        ))}
        {/*
          The `hidden sm:flex` header end-cluster above and this menu stay on
          screen together from 640px up, so every control in this row would
          otherwise be drawn twice. Mirror that cluster's own breakpoints: it
          shows the language switcher from sm (640) and Download from md (768),
          so hide the switcher from sm and the whole row from md, at which point
          both of its children are duplicates.
        */}
        <NavbarMenuItem className="mt-4 flex gap-2 md:hidden">
          <span className="contents sm:hidden">
            <LanguageSwitcher />
          </span>
          <DownloadCta
            className={`${BTN_WHITE} flex-1 px-5 py-3 text-[15px]`}
            cta="header"
            href={siteHref(downloadPath())}
            onOpen={() => {
              closeMenu();
              openModal();
            }}
          >
            {t("download")}
          </DownloadCta>
        </NavbarMenuItem>
      </NavbarMenu>
    </HeroUINavbar>
  );
};
