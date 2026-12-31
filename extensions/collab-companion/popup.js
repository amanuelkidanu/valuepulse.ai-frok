import { needsPermission, parseServer } from "./hosts.js";
import { confirmNotice, NOTICE_STATEMENT, noticePage, noticeText } from "./notice.js";

const $ = (id) => document.getElementById(id);
const show = (id) => ["setup", "idle", "busy", "uploading"].forEach((x) => ($(x).hidden = x != id));
let ticker;

async function render() {
  const { server, key } = await chrome.storage.local.get(["server", "key"]);
  const st = await chrome.runtime.sendMessage({ type: "state" });
  if (!server || !key) {
    $("server").value = server || "http://localhost:5276";
    return show("setup");
  }
  if (st?.state == "recording") {
    show("busy");
    $("recTitle").textContent = st.title;
    clearInterval(ticker);
    const tick = () => {
      const s = Math.floor((Date.now() - st.startedAt) / 1000);
      $("timer").textContent = `${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}`;
    };
    tick();
    ticker = setInterval(tick, 1000);
    return;
  }
  if (st?.state == "uploading") return show("uploading");
  show("idle");
  // the notice is confirmed for each recording: the box starts unticked
  $("noticeStatement").textContent = NOTICE_STATEMENT;
  $("noticeOk").checked = false;
  $("start").disabled = true;
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  $("tabTitle").textContent = tab?.title || tab?.url || "This tab";
  if (st?.last) $("idleMsg").textContent = st.last;
}

$("save").onclick = async () => {
  const parsed = parseServer($("server").value);
  const key = $("key").value.trim();
  if (parsed.error) return ($("setupMsg").textContent = parsed.error);
  const { server, pattern, origin } = parsed;
  // your own CollabIQ address: Chrome asks once to allow this one site (asked before anything else in the click, or Chrome refuses to prompt)
  if (needsPermission(origin)) {
    let allowed = false;
    try {
      allowed = await chrome.permissions.request({ origins: [pattern] });
    } catch {
      allowed = false;
    }
    if (!allowed)
      return ($("setupMsg").textContent = `The Companion needs access to ${new URL(origin).hostname} to send recordings there. Click Connect and choose Allow.`);
  }
  $("setupMsg").textContent = "Checking…";
  try {
    const r = await fetch(`${server}/collab/companion/hello`, { headers: { "X-Collab-Companion": key } });
    if (!r.ok) throw new Error(r.status == 401 ? "That key isn't valid." : `CollabIQ answered ${r.status}.`);
    const me = await r.json();
    await chrome.storage.local.set({ server, key, who: me.name });
    render();
  } catch (e) {
    $("setupMsg").textContent = e.message.includes("fetch") ? "Can't reach CollabIQ at that address." : e.message;
  }
};

$("noticeOk").onchange = () => ($("start").disabled = !$("noticeOk").checked);

const copy = async (text) => {
  try {
    await navigator.clipboard.writeText(text);
    $("idleMsg").textContent = "Notice copied. Paste it in the meeting chat.";
  } catch {
    $("idleMsg").textContent = text;
  }
};
$("copyNotice").onclick = () => copy(noticeText());
$("copyNoticeLink").onclick = async () => {
  // the notice page is served by the same CollabIQ the Companion is connected to
  const { app, server } = await chrome.storage.local.get(["app", "server"]);
  copy(noticeText(noticePage(app || new URL(server).origin)));
};

$("start").onclick = async () => {
  // no recording without the confirmed notice
  if (!$("noticeOk").checked) return ($("idleMsg").textContent = "Confirm the notice first.");
  $("start").disabled = true;
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  try {
    // must run here, in the click: Chrome only hands out a tab stream for a user gesture
    const streamId = await chrome.tabCapture.getMediaStreamId({ targetTabId: tab.id });
    const { server, key } = await chrome.storage.local.get(["server", "key"]);
    let noticeId;
    try {
      noticeId = await confirmNotice(server, key);
    } catch (e) {
      throw new Error(`The notice couldn't be saved, so recording didn't start. ${e.message}`);
    }
    const out = await chrome.runtime.sendMessage({ type: "start", streamId, noticeId, title: tab.title || "Recording", url: tab.url, mic: $("mic").checked });
    if (out?.error) throw new Error(out.error);
    if (out?.needMic) chrome.tabs.create({ url: chrome.runtime.getURL("mic.html") });
  } catch (e) {
    $("idleMsg").textContent = e.message;
  }
  render();
};

$("stop").onclick = async () => {
  $("stop").disabled = true;
  await chrome.runtime.sendMessage({ type: "stop" });
  render();
};

$("open").onclick = async (e) => {
  e.preventDefault();
  const { app } = await chrome.storage.local.get(["app"]);
  chrome.tabs.create({ url: (app || "https://localhost:7771") + "/collab/recordings" });
};
$("disconnect").onclick = async (e) => {
  e.preventDefault();
  await chrome.storage.local.remove(["key"]);
  render();
};

render();
