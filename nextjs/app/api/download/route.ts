import { NextResponse } from "next/server";

import { APPCAST_FETCH_TIMEOUT_MS } from "@/lib/shared/appcast";

type Platform = "mac" | "windows";
type WindowsArch = "x64" | "arm64";

// Force this route to be evaluated on every request so we always
// read the latest appcast and produce a fresh redirect.
export const dynamic = "force-dynamic";

function getAppcastFilename(platform: Platform) {
  return platform === "windows" ? "appcast-windows.xml" : "appcast.xml";
}

/**
 * Validate an untrusted `arch` query value against the allow-list of
 * supported Windows architectures. Returns `null` for any other value so
 * it can never reach the appcast lookup.
 */
function parseWindowsArch(input: string | null): WindowsArch | null {
  return input === "x64" || input === "arm64" ? input : null;
}

/**
 * Detect Windows architecture from User-Agent header.
 * ARM64 Windows reports "ARM64" or "ARM" in the UA string.
 * Default to x64 for all other cases (most common).
 */
function detectWindowsArch(userAgent: string): WindowsArch {
  const ua = userAgent.toLowerCase();

  if (ua.includes("arm64") || ua.includes("arm")) {
    return "arm64";
  }

  return "x64";
}

async function getLatestDownloadUrl(
  origin: string,
  platform: Platform,
  userAgent: string,
  explicitArch?: WindowsArch | null,
): Promise<string | null> {
  try {
    const appcastUrl = `${origin}/${getAppcastFilename(platform)}`;
    const res = await fetch(appcastUrl, {
      cache: "no-store",
      signal: AbortSignal.timeout(APPCAST_FETCH_TIMEOUT_MS),
    });

    if (!res.ok) return null;

    const xml = await res.text();

    // Read one <item> at a time, so a tag can only match its own item's
    // enclosure, whatever order the tags are in (#2943).
    let items: string[] = xml.match(/<item>[\s\S]*?<\/item>/gi) ?? [];

    if (platform === "windows") {
      // For Windows, use explicit arch if provided, otherwise detect from User-Agent
      const arch = explicitArch || detectWindowsArch(userAgent);
      const osTag = `<sparkle:os>windows-${arch}</sparkle:os>`;

      items = items.filter((item) => item.toLowerCase().includes(osTag));
    }

    // The feed lists the newest item first.
    const [latest] = items.flatMap(
      (item) => item.match(/<enclosure[^>]*url="([^"]+)"/i)?.[1] ?? [],
    );

    if (!latest) return null;

    const latestUrl = new URL(latest);

    return latestUrl.toString();
  } catch (error) {
    console.error("Error parsing appcast:", error);

    return null;
  }
}

function normalizePlatform(input: string | null): Platform {
  return input === "windows" ? "windows" : "mac";
}

/**
 * GET /api/download
 *
 * Derives the latest download URL from appcast.xml and issues a
 * redirect.
 *
 * Query params:
 * - platform: "mac" (default) or "windows"
 * - arch: "x64" or "arm64" (optional, for Windows only - overrides User-Agent detection)
 */
export async function GET(request: Request) {
  try {
    const url = new URL(request.url);
    const { origin, searchParams } = url;
    const platform = normalizePlatform(searchParams.get("platform"));
    const userAgent = request.headers.get("user-agent") || "";
    const archParam = parseWindowsArch(searchParams.get("arch"));
    const downloadUrl = await getLatestDownloadUrl(
      origin,
      platform,
      userAgent,
      archParam,
    );

    if (!downloadUrl) {
      return NextResponse.json(
        { error: "Failed to get latest download URL" },
        { status: 500 },
      );
    }

    // Redirect to the latest URL
    return NextResponse.redirect(downloadUrl);
  } catch (error) {
    console.error("Error generating download redirect:", error);

    return NextResponse.json(
      { error: "Internal server error" },
      { status: 500 },
    );
  }
}
