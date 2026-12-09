// Pure-browser 6-thread parallel Range downloader (used automatically when FluxDown desktop daemon is offline)
const activeJobs = new Map();

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || msg.target !== "offscreen") return;

  if (msg.type === "start-pure-download") {
    runPureMultiThreadDownload(msg.job).then(sendResponse).catch(err => {
      sendResponse({ ok: false, error: err ? String(err.message || err) : "Unknown error" });
    });
    return true;
  }

  if (msg.type === "revoke-blob" && msg.blobUrl) {
    try { URL.revokeObjectURL(msg.blobUrl); } catch {}
    sendResponse({ ok: true });
  }
});

async function fetchChunkWithRetry(url, start, end, onProgress, signal) {
  let attempt = 0;
  while (attempt < 3) {
    attempt++;
    try {
      const resp = await fetch(url, {
        method: "GET",
        headers: { Range: `bytes=${start}-${end}` },
        credentials: "include",
        signal
      });
      if (resp.status !== 206 && !(start === 0 && resp.status === 200)) {
        throw new Error(`HTTP ${resp.status}`);
      }
      const reader = resp.body.getReader();
      const parts = [];
      let received = 0;
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        parts.push(value);
        received += value.byteLength;
        onProgress(value.byteLength);
      }
      const merged = new Uint8Array(received);
      let off = 0;
      for (const p of parts) {
        merged.set(p, off);
        off += p.byteLength;
      }
      return merged;
    } catch (err) {
      if (signal && signal.aborted) throw err;
      if (attempt >= 3) throw err;
      await new Promise(r => setTimeout(r, 400 * attempt));
    }
  }
}

async function runPureMultiThreadDownload(job) {
  const { id, url, totalSize, threads = 6, mimeType = "application/octet-stream" } = job;
  const ctrl = new AbortController();
  activeJobs.set(id, ctrl);

  try {
    const numChunks = Math.max(2, Math.min(threads, 6, Math.ceil(totalSize / (512 * 1024))));
    const chunkSize = Math.ceil(totalSize / numChunks);
    let totalDone = 0;
    let lastReport = 0;

    const reportProgress = (delta) => {
      totalDone += delta;
      const now = Date.now();
      if (now - lastReport >= 350 || totalDone >= totalSize) {
        lastReport = now;
        const pct = Math.min(99, Math.round((totalDone * 100) / totalSize));
        chrome.runtime.sendMessage({ type: "pure-progress", id, pct, done: totalDone, total: totalSize }).catch(() => {});
      }
    };

    const promises = [];
    for (let i = 0; i < numChunks; i++) {
      const start = i * chunkSize;
      const end = Math.min(totalSize - 1, (i + 1) * chunkSize - 1);
      if (start > end) break;
      promises.push(fetchChunkWithRetry(url, start, end, reportProgress, ctrl.signal));
    }

    const buffers = await Promise.all(promises);
    const blob = new Blob(buffers, { type: mimeType });
    const blobUrl = URL.createObjectURL(blob);
    chrome.runtime.sendMessage({ type: "pure-progress", id, pct: 100, done: totalSize, total: totalSize }).catch(() => {});
    return { ok: true, blobUrl };
  } finally {
    activeJobs.delete(id);
  }
}
