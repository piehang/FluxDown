const DEFAULT_API = "http://127.0.0.1:19820";
let currentMode = "browser_stream";
let daemonOnline = false;

function renderModeButtons() {
  document.getElementById("btnModeBrowser").className = currentMode === "browser_stream" ? "seg-btn active" : "seg-btn";
  document.getElementById("btnModeDesktop").className = currentMode === "desktop_app" ? "seg-btn active" : "seg-btn";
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
    document.getElementById("statusTxt").textContent = "64T 在线";
    document.getElementById("speedVal").textContent = data.global_speed_human || "0 B/s";
    document.getElementById("activeTasksTxt").textContent = `${data.active_tasks || 0} 任务`;
    document.getElementById("threadsTxt").textContent = `${data.active_threads || 0}/${data.max_threads || 64}T`;
    document.getElementById("btnWake").textContent = "打开主窗口";
  } catch {
    daemonOnline = false;
    document.getElementById("statusDot").className = "dot";
    document.getElementById("statusTxt").textContent = "6T 离线";
    document.getElementById("speedVal").textContent = "0 B/s";
    document.getElementById("activeTasksTxt").textContent = "纯浏览器 6T";
    document.getElementById("threadsTxt").textContent = "0/6T";
    document.getElementById("btnWake").textContent = "启动后台引擎";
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
    document.getElementById("msgBox").textContent = "无效链接";
    return;
  }
  document.getElementById("txtManualUrl").value = "";
  chrome.runtime.sendMessage({ type: "manual-browser-download", url }, (res) => {
    if (res && res.ok) document.getElementById("msgBox").textContent = "已开始下载";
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
    setTimeout(refreshStatus, 1500);
  }
});

refreshStatus();
setInterval(refreshStatus, 1000);
