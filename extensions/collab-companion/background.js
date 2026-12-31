// CollabIQ Companion: the service worker keeps the recording state; the offscreen document records.
let state = { state: "idle" };

async function ensureOffscreen() {
  if (await chrome.offscreen.hasDocument()) return;
  await chrome.offscreen.createDocument({
    url: "offscreen.html",
    reasons: ["USER_MEDIA", "AUDIO_PLAYBACK"],
    justification: "Record the meeting tab and the microphone",
  });
}

chrome.runtime.onMessage.addListener((msg, _sender, reply) => {
  (async () => {
    if (msg.type == "state") return reply(state);
    if (msg.type == "start") {
      if (state.state == "recording") return reply({ error: "Already recording." });
      // the popup confirms the recording notice with CollabIQ first; without it nothing starts
      if (!msg.noticeId) return reply({ error: "Confirm the recording notice first." });
      const { server, key } = await chrome.storage.local.get(["server", "key"]);
      await ensureOffscreen();
      const out = await chrome.runtime.sendMessage({ target: "offscreen", type: "record", streamId: msg.streamId, noticeId: msg.noticeId, mic: msg.mic, server, key, title: msg.title, url: msg.url });
      if (out?.error) return reply(out);
      state = { state: "recording", title: msg.title, startedAt: Date.now() };
      chrome.action.setBadgeText({ text: "REC" });
      chrome.action.setBadgeBackgroundColor({ color: "#dc2626" });
      return reply({ ok: true, needMic: out?.needMic });
    }
    if (msg.type == "stop") {
      state = { ...state, state: "uploading" };
      chrome.action.setBadgeText({ text: "…" });
      chrome.runtime.sendMessage({ target: "offscreen", type: "stop" });
      return reply({ ok: true });
    }
    if (msg.type == "uploaded" || msg.type == "failed") {
      state = { state: "idle", last: msg.type == "uploaded" ? `Uploaded "${msg.title}". Transcript and notes are on the way.` : `Upload failed: ${msg.error}` };
      chrome.action.setBadgeText({ text: msg.type == "uploaded" ? "" : "!" });
      if (msg.app) chrome.storage.local.set({ app: msg.app });
      return reply({ ok: true });
    }
  })();
  return true;
});
