const NATIVE_HOST = "com.downloaddude.host";

// Per-tab sniffed media streams (in-memory for active service worker session)
const tabStreams = new Map();

chrome.runtime.onInstalled.addListener(() => {
  chrome.storage.local.get(["interceptEnabled"], (res) => {
    if (res.interceptEnabled === undefined) {
      chrome.storage.local.set({ interceptEnabled: true });
    }
  });

  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "dd-download-link",
      title: "Download with DownloadDude",
      contexts: ["link", "video", "audio"]
    });
    chrome.contextMenus.create({
      id: "dd-grab-video",
      title: "Grab Video / Audio with DownloadDude (yt-dlp)",
      contexts: ["page", "link", "video"]
    });
    chrome.contextMenus.create({
      id: "dd-grab-all-links",
      title: "Download all links on page with DownloadDude",
      contexts: ["page", "selection"]
    });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === "dd-grab-all-links") {
    if (tab?.id && tab.url?.startsWith("http")) {
      await collectAndSendPageLinks(tab.id, tab.url);
    }
    return;
  }

  const targetUrl = info.linkUrl || info.srcUrl || info.pageUrl || tab?.url;
  if (!targetUrl || !targetUrl.startsWith("http")) return;

  const { cookieHeader, netscape } = await getCookiesForUrl(targetUrl);
  const headers = { "User-Agent": navigator.userAgent };
  if (cookieHeader) headers["Cookie"] = cookieHeader;
  if (tab?.url) headers["Referer"] = tab.url;

  const action = info.menuItemId === "dd-grab-video" ? "add_media" : "add_download";
  await sendToNativeHost({
    action,
    url: targetUrl,
    referrer: tab?.url || null,
    userAgent: navigator.userAgent,
    cookiesNetscape: netscape,
    headers
  });
});

// Track download IDs we've already handled in this service worker session
const handledDownloadIds = new Set();

// Intercept standard Chrome downloads and hand off to DownloadDude
// Pauses Chrome's download immediately so DownloadDude can auto-launch if closed without creating duplicate files.
chrome.downloads.onCreated.addListener(async (downloadItem) => {
  // CRITICAL: On Chrome startup, Chrome replays chrome.downloads.onCreated for EVERY historical
  // entry in chrome://downloads! Ignore anything that isn't a brand-new, actively in-progress download.
  if (!downloadItem || downloadItem.state !== "in_progress" || downloadItem.endTime) return;

  const startedAt = downloadItem.startTime ? Date.parse(downloadItem.startTime) : NaN;
  if (Number.isFinite(startedAt) && Date.now() - startedAt > 15000) return;

  if (handledDownloadIds.has(downloadItem.id)) return;
  handledDownloadIds.add(downloadItem.id);
  if (handledDownloadIds.size > 500) {
    const oldest = handledDownloadIds.values().next().value;
    handledDownloadIds.delete(oldest);
  }

  const url = downloadItem.finalUrl || downloadItem.url;
  if (!url || !/^https?:\/\//i.test(url)) return;

  const { interceptEnabled = true } = await chrome.storage.local.get(["interceptEnabled"]);
  if (!interceptEnabled) return;

  // Pause immediately while NativeHost connects (or cold-launches DownloadDude)
  let paused = false;
  try {
    await chrome.downloads.pause(downloadItem.id);
    paused = true;
  } catch {
    // Download may have already completed if tiny
  }

  const { cookieHeader, netscape } = await getCookiesForUrl(url);
  const headers = { "User-Agent": navigator.userAgent };
  if (cookieHeader) headers["Cookie"] = cookieHeader;
  if (downloadItem.referrer) headers["Referer"] = downloadItem.referrer;

  const fileName = downloadItem.filename
    ? downloadItem.filename.split(/[\\/]/).pop()
    : null;

  const response = await sendToNativeHost({
    action: "add_download",
    url,
    fileName,
    referrer: downloadItem.referrer || null,
    userAgent: navigator.userAgent,
    cookiesNetscape: netscape,
    headers
  });

  if (response && response.ok) {
    try {
      await chrome.downloads.cancel(downloadItem.id);
      await chrome.downloads.erase({ id: downloadItem.id });
    } catch {
      // Already cancelled or completed
    }
  } else if (paused) {
    // Fallback: resume Chrome's download so the user never loses a file if the bridge fails
    try {
      await chrome.downloads.resume(downloadItem.id);
    } catch {
      // Ignore if user already cancelled
    }
  }
});

// Passive media stream sniffer (HLS / DASH / direct video files)
chrome.webRequest.onResponseStarted.addListener(
  async (details) => {
    if (details.tabId < 0 || !details.url.startsWith("http")) return;

    const ctHeader = (details.responseHeaders || []).find(
      (h) => h.name.toLowerCase() === "content-type"
    );
    const contentType = (ctHeader?.value || "").split(";")[0].trim().toLowerCase();
    const lowerUrl = details.url.toLowerCase();

    const isManifest =
      lowerUrl.includes(".m3u8") ||
      lowerUrl.includes(".mpd") ||
      contentType === "application/vnd.apple.mpegurl" ||
      contentType === "application/x-mpegurl" ||
      contentType === "application/dash+xml";

    const isDirectVideo =
      (contentType === "video/mp4" || contentType === "video/webm") &&
      !lowerUrl.includes("range=") &&
      !lowerUrl.includes(".m4s") &&
      !lowerUrl.includes(".ts");

    if (!isManifest && !isDirectVideo) return;

    const mimeBadge = lowerUrl.includes(".m3u8") || contentType.includes("mpegurl")
      ? "HLS"
      : lowerUrl.includes(".mpd") || contentType.includes("dash")
      ? "DASH"
      : "VIDEO";

    let pageTitle = "";
    let tabUrl = "";
    try {
      const tab = await chrome.tabs.get(details.tabId);
      pageTitle = tab.title || "";
      tabUrl = tab.url || "";
    } catch {
      return;
    }

    const list = tabStreams.get(details.tabId) || [];
    if (list.some((s) => s.url === details.url)) return;

    const entry = {
      url: details.url,
      pageTitle,
      referrer: tabUrl,
      mimeType: mimeBadge,
      detectedAt: Date.now()
    };
    list.unshift(entry);
    if (list.length > 25) list.pop();
    tabStreams.set(details.tabId, list);

    chrome.action.setBadgeBackgroundColor({ color: "#F97316", tabId: details.tabId });
    chrome.action.setBadgeText({ text: String(list.length), tabId: details.tabId });

    // Notify running desktop app passively (won't force-launch if closed)
    const { cookieHeader, netscape } = await getCookiesForUrl(details.url);
    const headers = { "User-Agent": navigator.userAgent };
    if (cookieHeader) headers["Cookie"] = cookieHeader;
    if (tabUrl) headers["Referer"] = tabUrl;

    await sendToNativeHost({
      action: "sniffed_media",
      url: details.url,
      pageTitle,
      referrer: tabUrl,
      mimeType: mimeBadge,
      cookiesNetscape: netscape,
      headers
    });
  },
  { urls: ["<all_urls>"] },
  ["responseHeaders"]
);

chrome.tabs.onRemoved.addListener((tabId) => tabStreams.delete(tabId));
chrome.tabs.onUpdated.addListener((tabId, changeInfo) => {
  if (changeInfo.status === "loading" && changeInfo.url) {
    tabStreams.delete(tabId);
    chrome.action.setBadgeText({ text: "", tabId });
  }
});

// Handle popup requests
chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  (async () => {
    if (msg.type === "ping") {
      const resp = await sendToNativeHost({ action: "ping" });
      sendResponse(resp);
      return;
    }

    if (msg.type === "launch_app") {
      const resp = await sendToNativeHost({ action: "focus" });
      sendResponse(resp);
      return;
    }

    if (msg.type === "get_tab_streams") {
      sendResponse({ streams: tabStreams.get(msg.tabId) || [] });
      return;
    }

    if (msg.type === "grab_media" || msg.type === "direct_download") {
      const { cookieHeader, netscape } = await getCookiesForUrl(msg.url);
      const headers = { "User-Agent": navigator.userAgent };
      if (cookieHeader) headers["Cookie"] = cookieHeader;
      if (msg.referrer) headers["Referer"] = msg.referrer;

      const resp = await sendToNativeHost({
        action: msg.type === "grab_media" ? "add_media" : "add_download",
        url: msg.url,
        referrer: msg.referrer || null,
        userAgent: navigator.userAgent,
        cookiesNetscape: netscape,
        headers
      });
      sendResponse(resp);
      return;
    }

    if (msg.type === "grab_all_links") {
      if (!msg.tabId || !msg.url?.startsWith("http")) {
        sendResponse({ ok: false, message: "Open a valid webpage first." });
        return;
      }
      const resp = await collectAndSendPageLinks(msg.tabId, msg.url);
      sendResponse(resp);
      return;
    }

    sendResponse({ ok: false, message: "Unknown message" });
  })();
  return true;
});

async function collectAndSendPageLinks(tabId, pageUrl) {
  try {
    const [{ result: links }] = await chrome.scripting.executeScript({
      target: { tabId },
      func: () => {
        const urls = new Set();
        const add = (raw) => {
          if (!raw) return;
          try {
            const abs = new URL(raw, location.href).href;
            if (abs.startsWith("http://") || abs.startsWith("https://")) {
              urls.add(abs.split("#")[0]);
            }
          } catch {}
        };
        document.querySelectorAll("a[href]").forEach((el) => add(el.getAttribute("href")));
        document.querySelectorAll("img[src], video[src], audio[src], source[src]").forEach((el) => add(el.getAttribute("src")));
        return Array.from(urls);
      }
    });

    if (!links || links.length === 0) {
      return { ok: false, message: "No links found on this page." };
    }

    const { cookieHeader, netscape } = await getCookiesForUrl(pageUrl);
    const headers = { "User-Agent": navigator.userAgent, Referer: pageUrl };
    if (cookieHeader) headers["Cookie"] = cookieHeader;

    return await sendToNativeHost({
      action: "batch_links",
      url: pageUrl,
      referrer: pageUrl,
      userAgent: navigator.userAgent,
      cookiesNetscape: netscape,
      headers,
      batchUrls: links
    });
  } catch (err) {
    return { ok: false, message: String(err) };
  }
}

function sendToNativeHost(payload) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(NATIVE_HOST, payload, (response) => {
        if (chrome.runtime.lastError) {
          resolve({ ok: false, message: chrome.runtime.lastError.message });
        } else {
          resolve(response || { ok: false, message: "No response" });
        }
      });
    } catch (err) {
      resolve({ ok: false, message: String(err) });
    }
  });
}

async function getCookiesForUrl(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    if (!cookies || cookies.length === 0) {
      return { cookieHeader: "", netscape: "" };
    }
    const cookieHeader = cookies.map((c) => `${c.name}=${c.value}`).join("; ");
    const lines = ["# Netscape HTTP Cookie File"];
    for (const c of cookies) {
      const includeSub = c.domain.startsWith(".") ? "TRUE" : "FALSE";
      const secure = c.secure ? "TRUE" : "FALSE";
      const exp = c.expirationDate ? Math.floor(c.expirationDate) : 0;
      lines.push(`${c.domain}\t${includeSub}\t${c.path}\t${secure}\t${exp}\t${c.name}\t${c.value}`);
    }
    return { cookieHeader, netscape: lines.join("\n") };
  } catch {
    return { cookieHeader: "", netscape: "" };
  }
}
