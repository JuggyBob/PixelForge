const REPO = "JuggyBob/PixelForge";
const LATEST_RELEASE_PAGE = `https://github.com/${REPO}/releases/latest`;

interface GithubAsset {
  name?: string;
  browser_download_url?: string;
}

interface GithubRelease {
  tag_name?: string;
  html_url?: string;
  assets?: GithubAsset[];
}

let tag = "";
let pageUrl = LATEST_RELEASE_PAGE;
let setupAssetUrl = "";
let msiAssetUrl = "";
let portableAssetUrl = "";

try {
  const headers: Record<string, string> = {
    Accept: "application/vnd.github+json",
  };
  const token = process.env.GITHUB_TOKEN;
  if (token) headers.Authorization = `Bearer ${token}`;

  const res = await fetch(`https://api.github.com/repos/${REPO}/releases/latest`, {
    headers,
    signal: AbortSignal.timeout(8000),
  });
  if (!res.ok) throw new Error(`GitHub releases API responded ${res.status}`);
  const data = (await res.json()) as GithubRelease;

  tag = typeof data.tag_name === "string" ? data.tag_name : "";
  pageUrl =
    typeof data.html_url === "string" && data.html_url
      ? data.html_url
      : tag
        ? `https://github.com/${REPO}/releases/tag/${tag}`
        : LATEST_RELEASE_PAGE;

  const assets = Array.isArray(data.assets) ? data.assets : [];
  const urlOf = (asset: GithubAsset | undefined) =>
    asset && typeof asset.browser_download_url === "string" && asset.browser_download_url
      ? asset.browser_download_url
      : "";

  const setupAsset =
    assets.find((a) => /-Setup-[^/]+-x64\.exe$/i.test(a.name ?? "")) ??
    assets.find((a) => (a.name ?? "").includes("Setup") && (a.name ?? "").toLowerCase().endsWith(".exe"));
  const msiAsset = assets.find((a) => (a.name ?? "").toLowerCase().endsWith(".msi"));
  const portableAsset = assets.find(
    (a) => (a.name ?? "").includes("Portable") && (a.name ?? "").toLowerCase().endsWith(".zip"),
  );

  setupAssetUrl = urlOf(setupAsset);
  msiAssetUrl = urlOf(msiAsset);
  portableAssetUrl = urlOf(portableAsset);
} catch {
  tag = "";
  pageUrl = LATEST_RELEASE_PAGE;
  setupAssetUrl = "";
  msiAssetUrl = "";
  portableAssetUrl = "";
}

export const releaseTag: string = tag;
export const releaseVersion: string = tag.replace(/^v/i, "");
export const releaseUrl: string = pageUrl;
export const setupExeUrl: string = setupAssetUrl || LATEST_RELEASE_PAGE;
export const setupUrl: string = setupExeUrl;
export const msiUrl: string = msiAssetUrl || LATEST_RELEASE_PAGE;
export const portableUrl: string = portableAssetUrl || LATEST_RELEASE_PAGE;
