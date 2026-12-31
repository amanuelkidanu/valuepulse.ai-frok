// The recording notice: nothing is recorded until the person confirms they may record and have told participants.
// CollabIQ keeps who confirmed and when. It is the recorder's own statement, not participants' consent.
// Same wording as the CollabIQ app (frontend/src/modules/collab/recordingNotice.tsx) and the server.

export const NOTICE_STATEMENT =
  "I host this meeting or have the host's permission, and I have told participants it is being recorded and transcribed.";

/** The standard notice to paste in the meeting chat. It stands on its own; the link to the notice page is extra. */
export function noticeText(link) {
  return (
    "Heads-up: I'm recording and transcribing this meeting with CollabIQ so that notes can be written. " +
    "The recording, transcript and notes will be kept by our organisation. " +
    "If you'd rather not be recorded, please tell me now." +
    (link ? ` More about this recording: ${link}` : "")
  );
}

/** The participant notice page served by the person's own CollabIQ (no meeting data on it), when its address is known. */
export function noticePage(app) {
  return app ? `${String(app).replace(/\/+$/, "")}/recording-notice.html` : "";
}

/** Asks CollabIQ to record the confirmation (who: the key's person; when: server time). Returns its id or throws. */
export async function confirmNotice(server, key, fetchImpl = fetch) {
  const r = await fetchImpl(`${server}/collab/companion/notice`, { method: "POST", headers: { "X-Collab-Companion": key } });
  if (!r.ok) throw new Error(r.status == 401 ? "That key isn't valid." : `CollabIQ answered ${r.status}.`);
  const out = await r.json();
  if (!out?.noticeId) throw new Error("CollabIQ didn't record the notice.");
  return out.noticeId;
}
