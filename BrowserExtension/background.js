const DEFAULT_SETTINGS = {
  autoIntercept: true,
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
    const timer = setTimeout(() => ctrl.abort(), 600);
    const res = await fetch(`${apiBase}/api/v1/health`, { signal: ctrl.signal });
    clearTimeout(timer);
    return res.ok;
  } catch {
    return false;
  }
}

async function dispatchToFluxDown({ url, fileName, referer, wakeProtocolOnFail }) {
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

function shouldInterceptDownload(item, cfg) {
  const url = item.finalUrl || item.url || "";
  if (!/^https?:\/\//i.test(url)) return false;
  if (url.startsWith("http://127.0.0.1") || url.startsWith("http://localhost")) return false;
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

  // Also intercept large binary octet-stream (> 10 MB)
  if (item.totalBytes >= 10 * 1024 * 1024) return true;
  return false;
}

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "fluxdown-link",
      title: "⚡ 使用 FluxDown 64 线程极速下载",
      contexts: ["link"]
    });
    chrome.contextMenus.create({
      id: "fluxdown-media",
      title: "⚡ 使用 FluxDown 下载此媒体资源",
      contexts: ["video", "audio", "image"]
    });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const targetUrl = info.linkUrl || info.srcUrl;
  if (!targetUrl || !/^https?:\/\//i.test(targetUrl)) return;
  await dispatchToFluxDown({
    url: targetUrl,
    referer: info.pageUrl || (tab && tab.url) || "",
    wakeProtocolOnFail: true
  });
});

chrome.downloads.onCreated.addListener(async (downloadItem) => {
  if (downloadItem.state && downloadItem.state !== "in_progress") return;
  const cfg = await getSettings();
  if (!cfg.autoIntercept) return;
  if (!shouldInterceptDownload(downloadItem, cfg)) return;

  // Only cancel browser native download if FluxDown daemon is actually reachable!
  const online = await isDaemonOnline(cfg.apiBase);
  if (!online) return;

  const targetUrl = downloadItem.finalUrl || downloadItem.url;
  let baseName = "";
  if (downloadItem.filename) {
    const parts = downloadItem.filename.replace(/\\/g, "/").split("/");
    baseName = parts[parts.length - 1];
  }

  try {
    await chrome.downloads.cancel(downloadItem.id);
    await chrome.downloads.erase({ id: downloadItem.id });
  } catch {
    return;
  }

  const ok = await dispatchToFluxDown({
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
