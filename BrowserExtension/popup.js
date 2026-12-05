const DEFAULT_API = "http://127.0.0.1:19820";

async function refreshStatus() {
  const cfg = await chrome.storage.local.get({ autoIntercept: true, apiBase: DEFAULT_API });
  document.getElementById("chkAuto").checked = cfg.autoIntercept;

  try {
    const res = await fetch(`${cfg.apiBase}/api/v1/health`);
    const data = await res.json();
    document.getElementById("statusDot").className = "dot online";
    document.getElementById("statusTxt").textContent = "引擎在线";
    document.getElementById("speedVal").textContent = data.global_speed_human || "0 B/s";
    document.getElementById("activeTasksTxt").textContent = `活动任务: ${data.active_tasks || 0}`;
    document.getElementById("threadsTxt").textContent = `线程: ${data.active_threads || 0} / ${data.max_threads || 64}`;
  } catch {
    document.getElementById("statusDot").className = "dot";
    document.getElementById("statusTxt").textContent = "未启动 (点击下方唤醒)";
  }
}

document.getElementById("chkAuto").addEventListener("change", (e) => {
  chrome.storage.local.set({ autoIntercept: e.target.checked });
});

document.getElementById("btnSend").addEventListener("click", async () => {
  const url = document.getElementById("txtManualUrl").value.trim();
  if (!/^https?:\/\//i.test(url)) {
    document.getElementById("msgBox").textContent = "请输入有效的 http/https 链接";
    return;
  }
  try {
    await fetch(`${DEFAULT_API}/api/v1/tasks`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ url, source: "浏览器接管", show_window: true })
    });
    document.getElementById("txtManualUrl").value = "";
    document.getElementById("msgBox").textContent = "✓ 已投递至 FluxDown！";
    refreshStatus();
  } catch {
    chrome.tabs.create({ url: `fluxdown://download?url=${encodeURIComponent(url)}` });
  }
});

document.getElementById("btnWake").addEventListener("click", async () => {
  try {
    await fetch(`${DEFAULT_API}/api/v1/window/show`, { method: "POST", body: "{}" });
  } catch {
    chrome.tabs.create({ url: "fluxdown://open" });
  }
});

refreshStatus();
setInterval(refreshStatus, 1000);
