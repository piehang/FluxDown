const DEFAULT_API = "http://127.0.0.1:19820";
let currentMode = "browser_stream";
let daemonOnline = false;

function renderModeButtons() {
  const b1 = document.getElementById("btnModeBrowser");
  const b2 = document.getElementById("btnModeDesktop");
  b1.className = currentMode === "browser_stream" ? "mode-btn active" : "mode-btn";
  b2.className = currentMode === "desktop_app" ? "mode-btn active" : "mode-btn";
  document.getElementById("msgBox").textContent = currentMode === "browser_stream"
    ? "当前：直接在浏览器原生下载栏 64 线程加速，不弹窗"
    : "当前：拦截下载并切换至 FluxDown 桌面窗口管理";
}

async function refreshStatus() {
  const cfg = await chrome.storage.local.get({
    autoIntercept: true,
    mode: "browser_stream",
    apiBase: DEFAULT_API
  });
  document.getElementById("chkAuto").checked = cfg.autoIntercept;
  currentMode = cfg.mode || "browser_stream";
  renderModeButtons();

  try {
    const res = await fetch(`${cfg.apiBase}/api/v1/health`);
    const data = await res.json();
    daemonOnline = true;
    document.getElementById("statusDot").className = "dot online";
    document.getElementById("statusTxt").textContent = "64 线程引擎在线";
    document.getElementById("speedVal").textContent = data.global_speed_human || "0 B/s";
    document.getElementById("activeTasksTxt").textContent = `加速中任务: ${data.active_tasks || 0}`;
    document.getElementById("threadsTxt").textContent = `并发线程: ${data.active_threads || 0} / ${data.max_threads || 64}`;
    document.getElementById("btnWake").textContent = "🖥 打开 FluxDown 桌面监控";
  } catch {
    daemonOnline = false;
    document.getElementById("statusDot").className = "dot";
    document.getElementById("statusTxt").textContent = "纯浏览器 6 线程待命";
    document.getElementById("speedVal").textContent = "离线加速可用";
    document.getElementById("activeTasksTxt").textContent = "≤150MB 自动 6 线程分片";
    document.getElementById("threadsTxt").textContent = "开启托盘可解锁 64 线程";
    document.getElementById("btnWake").textContent = "⚡ 静默启动 64 线程后台引擎";
  }
}

document.getElementById("chkAuto").addEventListener("change", (e) => {
  chrome.storage.local.set({ autoIntercept: e.target.checked });
});

document.getElementById("btnModeBrowser").addEventListener("click", () => {
  currentMode = "browser_stream";
  chrome.storage.local.set({ mode: currentMode });
  renderModeButtons();
});

document.getElementById("btnModeDesktop").addEventListener("click", () => {
  currentMode = "desktop_app";
  chrome.storage.local.set({ mode: currentMode });
  renderModeButtons();
});

document.getElementById("btnSend").addEventListener("click", async () => {
  const url = document.getElementById("txtManualUrl").value.trim();
  if (!/^https?:\/\//i.test(url)) {
    document.getElementById("msgBox").textContent = "请输入有效的 http/https 链接";
    return;
  }
  document.getElementById("txtManualUrl").value = "";
  document.getElementById("msgBox").textContent = "⚡ 正在启动多线程加速下载...";
  chrome.runtime.sendMessage({ type: "manual-browser-download", url }, (res) => {
    if (res && res.ok) {
      document.getElementById("msgBox").textContent = res.via === "browser_stream"
        ? "✓ 已在浏览器下载栏开始 64 线程加速！"
        : res.via === "pure_browser"
          ? "✓ 纯浏览器 6 线程加速下载完成！"
          : "✓ 已开始下载！";
    }
    refreshStatus();
  });
});

document.getElementById("btnWake").addEventListener("click", async () => {
  if (daemonOnline) {
    try {
      await fetch(`${DEFAULT_API}/api/v1/window/show`, { method: "POST", body: "{}" });
    } catch {
      chrome.tabs.create({ url: "fluxdown://open" });
    }
  } else {
    chrome.tabs.create({ url: "fluxdown://tray", active: false });
    document.getElementById("msgBox").textContent = "正在后台静默启动 64 线程引擎...";
    setTimeout(refreshStatus, 1500);
  }
});

refreshStatus();
setInterval(refreshStatus, 1000);
