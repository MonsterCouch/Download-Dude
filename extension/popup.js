const statusEl = document.getElementById("status");
const launchAppBtn = document.getElementById("launchAppBtn");
const interceptToggle = document.getElementById("interceptToggle");
const grabPageBtn = document.getElementById("grabPageBtn");
const grabAllLinksBtn = document.getElementById("grabAllLinksBtn");
const streamsList = document.getElementById("streamsList");
const feedbackEl = document.getElementById("feedback");

let activeTab = null;

async function init() {
  const { interceptEnabled = true } = await chrome.storage.local.get(["interceptEnabled"]);
  interceptToggle.checked = interceptEnabled;

  interceptToggle.addEventListener("change", () => {
    chrome.storage.local.set({ interceptEnabled: interceptToggle.checked });
  });

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  activeTab = tab;

  // Ping desktop app
  chrome.runtime.sendMessage({ type: "ping" }, (resp) => {
    if (resp && resp.ok) {
      statusEl.textContent = "Connected to DownloadDude desktop";
      statusEl.className = "status online";
      launchAppBtn.style.display = "none";
    } else if (resp?.message && /native messaging host not found|forbidden/i.test(resp.message)) {
      statusEl.textContent = "Native host not registered! Run register-chrome-host.ps1";
      statusEl.className = "status offline";
      feedbackEl.textContent = `Extension ID: ${chrome.runtime.id}`;
      launchAppBtn.style.display = "none";
    } else {
      statusEl.textContent = "App closed (auto-launches on download)";
      statusEl.className = "status offline";
      launchAppBtn.style.display = "inline-block";
    }
  });

  launchAppBtn.addEventListener("click", () => {
    launchAppBtn.disabled = true;
    launchAppBtn.textContent = "Opening...";
    chrome.runtime.sendMessage({ type: "launch_app" }, (resp) => {
      if (resp && resp.ok) {
        statusEl.textContent = "Connected to DownloadDude desktop";
        statusEl.className = "status online";
        launchAppBtn.style.display = "none";
      } else {
        launchAppBtn.disabled = false;
        launchAppBtn.textContent = "Open App";
        feedbackEl.textContent = `Bridge error: ${resp?.message || "Run scripts\\register-chrome-host.ps1"}`;
      }
    });
  });

  // Load detected streams for this tab
  if (activeTab?.id) {
    chrome.runtime.sendMessage({ type: "get_tab_streams", tabId: activeTab.id }, (resp) => {
      const streams = resp?.streams || [];
      if (streams.length === 0) return;

      streamsList.innerHTML = "";
      streamsList.className = "";
      for (const s of streams) {
        const row = document.createElement("div");
        row.className = "stream-item";

        const info = document.createElement("div");
        const badge = document.createElement("span");
        badge.className = "badge";
        badge.textContent = s.mimeType || "STREAM";

        const urlSpan = document.createElement("div");
        urlSpan.className = "stream-url";
        urlSpan.title = s.url;
        urlSpan.appendChild(badge);
        urlSpan.appendChild(document.createTextNode(s.url));
        info.appendChild(urlSpan);

        const btn = document.createElement("button");
        btn.className = "mini";
        btn.textContent = "Grab";
        btn.addEventListener("click", () => {
          feedbackEl.textContent = "Sending stream to DownloadDude...";
          chrome.runtime.sendMessage(
            { type: "grab_media", url: s.url, referrer: activeTab?.url },
            (r) => {
              feedbackEl.textContent = r?.ok
                ? "Sent to DownloadDude!"
                : `Error: ${r?.message || "Register native host first"}`;
            }
          );
        });

        row.appendChild(info);
        row.appendChild(btn);
        streamsList.appendChild(row);
      }
    });
  }
}

grabPageBtn.addEventListener("click", () => {
  if (!activeTab?.url || !activeTab.url.startsWith("http")) {
    feedbackEl.textContent = "Open a webpage with video/audio first.";
    return;
  }

  feedbackEl.textContent = "Opening format picker in DownloadDude...";
  chrome.runtime.sendMessage(
    { type: "grab_media", url: activeTab.url, referrer: activeTab.url },
    (resp) => {
      if (resp && resp.ok) {
        feedbackEl.textContent = "Sent! Check DownloadDude window.";
      } else {
        feedbackEl.textContent = `Bridge error: ${resp?.message || "Run scripts\\register-chrome-host.ps1"}`;
      }
    }
  );
});

grabAllLinksBtn.addEventListener("click", () => {
  if (!activeTab?.id || !activeTab.url?.startsWith("http")) {
    feedbackEl.textContent = "Open a webpage first.";
    return;
  }

  feedbackEl.textContent = "Extracting all page links for Batch Jobs...";
  chrome.runtime.sendMessage(
    { type: "grab_all_links", tabId: activeTab.id, url: activeTab.url },
    (resp) => {
      if (resp && resp.ok) {
        feedbackEl.textContent = `${resp.message || "Links sent!"} Check DownloadDude.`;
      } else {
        feedbackEl.textContent = `Error: ${resp?.message || "Register native host first"}`;
      }
    }
  );
});

init();
