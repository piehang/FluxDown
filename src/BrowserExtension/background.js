const DEFAULT_SETTINGS = {
  autoIntercept: true,
  mode: "browser_stream", // "browser_stream" (直接在浏览器下载栏加速) | "desktop_app" (交由桌面端接管)
  pureBrowserFallback: true,
  apiBase: "http://127.0.0.1:19820",
  minSizeMb: 0,
  exts: [
    "zip", "7z", "rar", "tar", "gz", "bz2", "xz", "tgz",
    "exe", "msi", "msix", "dmg", "pkg", "apk", "deb", "rpm", "appimage",
    "iso", "img", "vhdx", "ova",
    "mp4", "mkv", "mov", "avi", "webm", "flac", "mp3",
    "bin", "whl", "gguf", "safetensors", "onnx", "pt", "pth", "pdf"
  ]
};

const bypassedUrls = new Set();
const pureDownloadStates = new Map();

async function getSettings() {
  const data = await chrome.storage.local.get(DEFAULT_SETTINGS);
  return Object.assign({}, DEFAULT_SETTINGS, data);
}

async function getCookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    if (!cookies || !cookies.length) return "";
    return cookies.map(c => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

async function isDaemonOnline(apiBase) {
  try {
    const ctrl = new AbortController();
    const timer = setTimeout(() => ctrl.abort(), 450);
    const res = await fetch(`${apiBase}/api/v1/health`, { signal: ctrl.signal });
    clearTimeout(timer);
    return res.ok;
  } catch {
    return false;
  }
}

async function prepareBrowserStream({ url, fileName, referer, apiBase }) {
  const cookie = await getCookieHeader(url);
  const payload = {
    url,
    file_name: fileName || undefined,
    referer: referer || undefined,
    cookie: cookie || undefined,
    user_agent: navigator.userAgent
  };

  try {
    const ctrl = new AbortController();
    const timer = setTimeout(() => ctrl.abort(), 1500);
    const resp = await fetch(`${apiBase}/api/v1/stream/prepare`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
      signal: ctrl.signal
    });
    clearTimeout(timer);
    if (!resp.ok) return null;
    const data = await resp.json();
    if (data && data.ok && data.stream_url) return data;
  } catch {
    return null;
  }
  return null;
}

async function dispatchToDesktopApp({ url, fileName, referer, wakeProtocolOnFail }) {
  const cfg = await getSettings();
  const cookie = await getCookieHeader(url);
  const payload = {
    url,
    file_name: fileName || undefined,
    referer: referer || undefined,
    cookie: cookie || undefined,
    user_agent: navigator.userAgent,
    source: "浏览器接管",
    show_window: true
  };

  try {
    const ctrl = new AbortController();
    const timer = setTimeout(() => ctrl.abort(), 1500);
    const resp = await fetch(`${cfg.apiBase}/api/v1/tasks`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
      signal: ctrl.signal
    });
    clearTimeout(timer);
    if (resp.ok) return true;
  } catch {
    // Fallback to custom URL protocol when explicitly invoked
  }

  if (wakeProtocolOnFail) {
    const proto = `fluxdown://download?url=${encodeURIComponent(url)}` +
      (fileName ? `&filename=${encodeURIComponent(fileName)}` : "") +
      (referer ? `&referer=${encodeURIComponent(referer)}` : "");
    chrome.tabs.create({ url: proto, active: true });
    return true;
  }
  return false;
}

async function ensureOffscreenDocument() {
  if (!chrome.offscreen) return false;
  try {
    const has = await chrome.offscreen.hasDocument();
    if (has) return true;
    await chrome.offscreen.createDocument({
      url: "offscreen.html",
      reasons: ["BLOBS"],
      justification: "Multi-threaded in-browser Range download acceleration when FluxDown daemon is offline."
    });
    return true;
  } catch {
    return false;
  }
}

async function probeRangeSupport(url) {
  try {
    const ctrl = new AbortController();
    const timer = setTimeout(() => ctrl.abort(), 2500);
    const resp = await fetch(url, {
      method: "GET",
      headers: { Range: "bytes=0-0" },
      credentials: "include",
      signal: ctrl.signal
    });
    clearTimeout(timer);
    if (resp.status !== 206) return null;
    const cr = resp.headers.get("Content-Range") || "";
    const m = /bytes\s+0-0\/(\d+)/i.exec(cr);
    if (!m) return null;
    const totalSize = parseInt(m[1], 10);
    const mimeType = resp.headers.get("Content-Type") || "application/octet-stream";
    try { resp.body && resp.body.cancel(); } catch {}
    return { totalSize, mimeType };
  } catch {
    return null;
  }
}

async function tryPureBrowserMultiThread(url, fileName) {
  const probe = await probeRangeSupport(url);
  // Pure browser fallback handles 2 MB .. 150 MB safely inside browser memory
  if (!probe || probe.totalSize < 2 * 1024 * 1024 || probe.totalSize > 150 * 1024 * 1024) {
    return false;
  }
  const okOff = await ensureOffscreenDocument();
  if (!okOff) return false;

  const jobId = `pure_${Date.now()}_${Math.random().toString(36).slice(2, 7)}`;
  pureDownloadStates.set(jobId, { fileName: fileName || "download.bin", pct: 0 });
  chrome.action.setBadgeBackgroundColor({ color: "#10B981" });
  chrome.action.setBadgeText({ text: "1%" });

  const res = await chrome.runtime.sendMessage({
    target: "offscreen",
    type: "start-pure-download",
    job: { id: jobId, url, totalSize: probe.totalSize, threads: 6, mimeType: probe.mimeType }
  });

  pureDownloadStates.delete(jobId);
  if (pureDownloadStates.size === 0) chrome.action.setBadgeText({ text: "" });

  if (res && res.ok && res.blobUrl) {
    bypassedUrls.add(res.blobUrl);
    chrome.downloads.download({
      url: res.blobUrl,
      filename: fileName || undefined
    }, () => {
      setTimeout(() => {
        chrome.runtime.sendMessage({ target: "offscreen", type: "revoke-blob", blobUrl: res.blobUrl }).catch(() => {});
      }, 60000);
    });
    return true;
  }
  return false;
}

function shouldInterceptDownload(item, cfg) {
  const url = item.finalUrl || item.url || "";
  if (!/^https?:\/\//i.test(url)) return false;
  if (url.startsWith("http://127.0.0.1") || url.startsWith("http://localhost")) return false;
  if (url.includes("/api/v1/stream/")) return false;
  if (bypassedUrls.has(url)) {
    bypassedUrls.delete(url);
    return false;
  }

  // Check minimum size if known
  if (cfg.minSizeMb > 0 && item.totalBytes > 0) {
    if (item.totalBytes >= cfg.minSizeMb * 1024 * 1024) return true;
  }

  // Check file extension from filename or URL
  const checkStr = (item.filename || url.split("?")[0]).toLowerCase();
  const dotIdx = checkStr.lastIndexOf(".");
  if (dotIdx > 0) {
    const ext = checkStr.substring(dotIdx + 1).replace(/[^a-z0-9]/g, "");
    if (cfg.exts.includes(ext)) return true;
  }

  // Also intercept large binary downloads (> 5 MB)
  if (item.totalBytes >= 5 * 1024 * 1024) return true;
  return false;
}

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (msg && msg.type === "pure-progress") {
    const st = pureDownloadStates.get(msg.id);
    if (st) {
      st.pct = msg.pct;
      chrome.action.setBadgeBackgroundColor({ color: "#10B981" });
      chrome.action.setBadgeText({ text: msg.pct >= 100 ? "" : `${msg.pct}%` });
    }
    return;
  }
  if (msg && msg.type === "get-pure-jobs") {
    sendResponse(Array.from(pureDownloadStates.values()));
    return;
  }
  if (msg && msg.type === "manual-browser-download") {
    (async () => {
      const cfg = await getSettings();
      const online = await isDaemonOnline(cfg.apiBase);
      if (online && cfg.mode === "browser_stream") {
        const prep = await prepareBrowserStream({ url: msg.url, apiBase: cfg.apiBase });
        if (prep && prep.stream_url) {
          chrome.downloads.download({ url: prep.stream_url });
          sendResponse({ ok: true, via: "browser_stream" });
          return;
        }
      }
      if (online && cfg.mode === "desktop_app") {
        const ok = await dispatchToDesktopApp({ url: msg.url, wakeProtocolOnFail: true });
        sendResponse({ ok, via: "desktop_app" });
        return;
      }
      const pureOk = await tryPureBrowserMultiThread(msg.url, "");
      if (pureOk) {
        sendResponse({ ok: true, via: "pure_browser" });
        return;
      }
      bypassedUrls.add(msg.url);
      chrome.downloads.download({ url: msg.url });
      sendResponse({ ok: true, via: "native" });
    })();
    return true;
  }
});

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "fluxdown-link",
      title: "⚡ 使用 FluxDown 浏览器极速加速下载",
      contexts: ["link"]
    });
    chrome.contextMenus.create({
      id: "fluxdown-media",
      title: "⚡ 使用 FluxDown 加速下载此媒体",
      contexts: ["video", "audio", "image"]
    });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const targetUrl = info.linkUrl || info.srcUrl;
  if (!targetUrl || !/^https?:\/\//i.test(targetUrl)) return;
  const referer = info.pageUrl || (tab && tab.url) || "";
  const cfg = await getSettings();
  const online = await isDaemonOnline(cfg.apiBase);

  if (cfg.mode === "browser_stream") {
    if (online) {
      const prep = await prepareBrowserStream({ url: targetUrl, referer, apiBase: cfg.apiBase });
      if (prep && prep.stream_url) {
        chrome.downloads.download({ url: prep.stream_url });
        return;
      }
    }
    if (cfg.pureBrowserFallback) {
      const pureOk = await tryPureBrowserMultiThread(targetUrl, "");
      if (pureOk) return;
    }
    bypassedUrls.add(targetUrl);
    chrome.downloads.download({ url: targetUrl });
    return;
  }

  await dispatchToDesktopApp({
    url: targetUrl,
    referer,
    wakeProtocolOnFail: true
  });
});

chrome.downloads.onCreated.addListener(async (downloadItem) => {
  if (downloadItem.state && downloadItem.state !== "in_progress") return;
  const cfg = await getSettings();
  if (!cfg.autoIntercept) return;
  if (!shouldInterceptDownload(downloadItem, cfg)) return;

  const targetUrl = downloadItem.finalUrl || downloadItem.url;
  let baseName = "";
  if (downloadItem.filename) {
    const parts = downloadItem.filename.replace(/\\/g, "/").split("/");
    baseName = parts[parts.length - 1];
  }

  const online = await isDaemonOnline(cfg.apiBase);

  // MODE 1 (DEFAULT): Accelerate directly inside Chrome/Edge's own download manager!
  if (cfg.mode === "browser_stream") {
    if (online) {
      const prep = await prepareBrowserStream({
        url: targetUrl,
        fileName: baseName,
        referer: downloadItem.referrer || "",
        apiBase: cfg.apiBase
      });
      if (!prep || !prep.stream_url) return;

      try {
        await chrome.downloads.cancel(downloadItem.id);
        await chrome.downloads.erase({ id: downloadItem.id });
      } catch {
        return;
      }

      chrome.downloads.download({
        url: prep.stream_url,
        filename: baseName || undefined
      });
      return;
    }

    // Daemon offline: try built-in pure-browser 6-thread Range acceleration for 2..150MB files
    if (cfg.pureBrowserFallback) {
      const probe = await probeRangeSupport(targetUrl);
      if (probe && probe.totalSize >= 2 * 1024 * 1024 && probe.totalSize <= 150 * 1024 * 1024) {
        try {
          await chrome.downloads.cancel(downloadItem.id);
          await chrome.downloads.erase({ id: downloadItem.id });
        } catch {
          return;
        }
        const ok = await tryPureBrowserMultiThread(targetUrl, baseName);
        if (!ok) {
          bypassedUrls.add(targetUrl);
          chrome.downloads.download({ url: targetUrl, filename: baseName || undefined });
        }
      }
    }
    return;
  }

  // MODE 2: Hand off to FluxDown Desktop GUI window
  if (!online) return;

  try {
    await chrome.downloads.cancel(downloadItem.id);
    await chrome.downloads.erase({ id: downloadItem.id });
  } catch {
    return;
  }

  const ok = await dispatchToDesktopApp({
    url: targetUrl,
    fileName: baseName,
    referer: downloadItem.referrer || "",
    wakeProtocolOnFail: false
  });

  if (!ok) {
    bypassedUrls.add(targetUrl);
    chrome.downloads.download({ url: targetUrl });
  }
});
