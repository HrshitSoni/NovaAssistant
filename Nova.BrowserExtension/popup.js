const statusEl = document.getElementById("status");
const btn = document.getElementById("reconnect");

function refresh() {
  chrome.runtime.sendMessage({ type: "status" }, (res) => {
    if (res && res.connected) {
      statusEl.textContent = "Connected to Nova MacAgent";
      statusEl.className = "on";
    } else {
      statusEl.textContent = "Disconnected (start Nova.MacAgent)";
      statusEl.className = "off";
    }
  });
}

btn.addEventListener("click", () => {
  chrome.runtime.sendMessage({ type: "reconnect" }, () => {
    setTimeout(refresh, 500);
  });
});

refresh();
