// Records the captured tab (video + audio) mixed with the microphone, plus a small audio-only file for transcription.
let rec, audioRec, ctx, streams = [], parts = [], audioParts = [], job;

chrome.runtime.onMessage.addListener((msg, _s, reply) => {
  if (msg.target != "offscreen") return;
  if (msg.type == "record") start(msg).then(reply, (e) => reply({ error: String(e.message || e) }));
  if (msg.type == "stop") stop();
  return true;
});

async function start(msg) {
  job = { ...msg, startedAt: new Date().toISOString(), t0: Date.now() };
  const tab = await navigator.mediaDevices.getUserMedia({
    audio: { mandatory: { chromeMediaSource: "tab", chromeMediaSourceId: msg.streamId } },
    video: { mandatory: { chromeMediaSource: "tab", chromeMediaSourceId: msg.streamId, maxWidth: 1920, maxHeight: 1080, maxFrameRate: 15 } },
  });
  streams = [tab];
  ctx = new AudioContext();
  const mix = ctx.createMediaStreamDestination();
  const tabAudio = ctx.createMediaStreamSource(tab);
  tabAudio.connect(mix);
  tabAudio.connect(ctx.destination); // keep the meeting audible while capturing
  let needMic = false;
  if (msg.mic) {
    try {
      const mic = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
      streams.push(mic);
      ctx.createMediaStreamSource(mic).connect(mix);
    } catch {
      needMic = true; // permission not granted yet: the popup opens mic.html to ask once
    }
  }
  const mixed = mix.stream.getAudioTracks()[0];
  const av = new MediaStream([...tab.getVideoTracks(), mixed]);
  parts = []; audioParts = [];
  rec = new MediaRecorder(av, { mimeType: pick(["video/webm;codecs=vp9,opus", "video/webm;codecs=vp8,opus", "video/webm"]), videoBitsPerSecond: 1_200_000 });
  rec.ondataavailable = (e) => e.data.size && parts.push(e.data);
  audioRec = new MediaRecorder(new MediaStream([mixed]), { mimeType: "audio/webm;codecs=opus", audioBitsPerSecond: 32000 });
  audioRec.ondataavailable = (e) => e.data.size && audioParts.push(e.data);
  rec.start(5000);
  audioRec.start(5000);
  // the tab closed or navigated away: stop and keep what was recorded
  tab.getVideoTracks()[0].addEventListener("ended", () => stop());
  return { ok: true, needMic };
}

function pick(types) {
  return types.find((t) => MediaRecorder.isTypeSupported(t)) || "";
}

async function stop() {
  if (!rec || rec.state == "inactive") return;
  const done = (r) => new Promise((res) => ((r.onstop = res), r.stop()));
  await Promise.all([done(rec), done(audioRec)]);
  streams.forEach((s) => s.getTracks().forEach((t) => t.stop()));
  ctx?.close();
  const video = new Blob(parts, { type: "video/webm" });
  const audio = new Blob(audioParts, { type: "audio/webm" });
  const form = new FormData();
  form.append("title", job.title);
  form.append("startedAt", job.startedAt);
  form.append("durationSeconds", String(Math.round((Date.now() - job.t0) / 1000)));
  form.append("source", job.url || "");
  form.append("noticeId", job.noticeId || "");
  form.append("video", video, "recording.webm");
  form.append("audio", audio, "audio.webm");
  try {
    const r = await fetch(`${job.server}/collab/companion/recordings`, { method: "POST", headers: { "X-Collab-Companion": job.key }, body: form });
    if (!r.ok) throw new Error((await r.json().catch(() => null))?.message || `ValuePulse answered ${r.status}`);
    const out = await r.json();
    chrome.runtime.sendMessage({ type: "uploaded", title: job.title, app: out.appUrl });
  } catch (e) {
    chrome.runtime.sendMessage({ type: "failed", error: String(e.message || e) });
  }
  rec = audioRec = null;
}
