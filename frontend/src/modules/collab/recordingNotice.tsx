import m from "mithril";
import { $U } from "@core/utilities";
import { collabApi, copyText } from "./collab";

/**
 * The recording notice: before any recording starts, the person recording confirms they may record and have told the
 * participants. The server keeps who confirmed and when. This is the recorder's own statement (user-confirmed notice),
 * not participants' consent, and the copy never claims more.
 */

/** Must match CollabRecordingService.NoticeStatement on the server. */
export const NOTICE_STATEMENT =
    "I host this meeting or have the host's permission, and I have told participants it is being recorded and transcribed.";

/** The static participant notice page every CollabIQ serves (no meeting data on it). */
export const noticePageUrl = (origin = location.origin) => `${origin}/recording-notice.html`;

/** The standard notice to paste in the meeting chat or say aloud. It makes sense on its own; the link is extra. */
export const noticeText = (link?: string) =>
    "Heads-up: I'm recording and transcribing this meeting with CollabIQ so that notes can be written. " +
    "The recording, transcript and notes will be kept by our organisation. " +
    "If you'd rather not be recorded, please tell me now." +
    (link ? ` More about this recording: ${link}` : "");

/** A confirmed notice: the id is on its way from the server (the browser's share picker must open in the same click). */
export type Notice = { id: Promise<string> };

interface NoticeAttrs extends VPTypeApp.DialogAttributes {
    done: (n: Notice | null) => void;
    action?: string;
}

const NoticeDialog: m.ClosureComponent<NoticeAttrs> = ({ attrs }) => {
    (attrs as Required<VPTypeApp.DialogAttributes>)._screen.size = "small";
    let ticked = false,
        settled = false;
    const finish = (n: Notice | null) => {
        if (settled) return;
        settled = true;
        attrs.done(n);
    };
    return {
        // closed any other way (Esc, the backdrop): nothing starts
        onremove: () => finish(null),
        view: () => (
            <article data-collab-new data-rec-notice>
                <h3>Before you record</h3>
                <p>
                    Tell everyone in the meeting that you are recording. Paste this in the meeting chat or read it out:
                </p>
                <blockquote data-notice-text>{noticeText()}</blockquote>
                <div data-notice-copy>
                    <button type="button" data-copy-notice onclick={() => copyText(noticeText(), "Notice copied")}>
                        <i class="vp:i-[solar--copy-linear]" /> Copy notice
                    </button>
                    <button
                        type="button"
                        data-copy-notice-link
                        onclick={() => copyText(noticeText(noticePageUrl()), "Notice copied")}
                    >
                        <i class="vp:i-[solar--link-linear]" /> Copy with a link to the notice page
                    </button>
                </div>
                <label data-notice-confirm>
                    <input
                        type="checkbox"
                        checked={ticked}
                        onchange={(e: Event) => (ticked = (e.target as HTMLInputElement).checked)}
                    />
                    <span>{NOTICE_STATEMENT}</span>
                </label>
                <p data-hint>CollabIQ keeps your name and the time you confirmed with the recording.</p>
                <div data-ask-actions>
                    <button type="button" onclick={() => (finish(null), $U.dialog.close(attrs))}>
                        Cancel
                    </button>
                    <button
                        type="button"
                        data-primary
                        data-start-after-notice
                        disabled={!ticked}
                        onclick={() => {
                            if (!ticked) return;
                            finish(confirmNow());
                            $U.dialog.close(attrs);
                        }}
                    >
                        <i class="vp:i-[solar--record-circle-bold]" /> {attrs.action ?? "Start recording"}
                    </button>
                </div>
            </article>
        ),
    };
};

/** Tells the server the notice was confirmed (it records who and when) and returns the confirmation's id. */
export const confirmNow = (): Notice => ({ id: collabApi.confirmNotice().then((r) => r.noticeId) });

/** Asks for the notice; resolves with the confirmation, or null when the person cancels. */
export const askNotice = (action?: string) =>
    new Promise<Notice | null>((done) => $U.dialog.open(NoticeDialog, { done, action } as NoticeAttrs));

/** The confirmation checkbox inside another dialog (the recorder's setup): same wording and copy buttons. */
export const NoticeFields: m.ClosureComponent<{ ticked: boolean; onchange: (v: boolean) => void }> = () => ({
    view: ({ attrs }) => (
        <div data-rec-notice-inline>
            <div data-notice-copy>
                <button type="button" data-copy-notice onclick={() => copyText(noticeText(), "Notice copied")}>
                    <i class="vp:i-[solar--copy-linear]" /> Copy notice
                </button>
                <button
                    type="button"
                    data-copy-notice-link
                    onclick={() => copyText(noticeText(noticePageUrl()), "Notice copied")}
                >
                    <i class="vp:i-[solar--link-linear]" /> Copy with link
                </button>
            </div>
            <label data-notice-confirm>
                <input
                    type="checkbox"
                    checked={attrs.ticked}
                    onchange={(e: Event) => attrs.onchange((e.target as HTMLInputElement).checked)}
                />
                <span>{NOTICE_STATEMENT}</span>
            </label>
        </div>
    ),
});

/** "Notice confirmed by Ana Analyst · 30 Dec 2026, 14:02" for the library and the recording page. */
export const noticeLabel = (at?: string | null, by?: string | null) => {
    if (!at) return "";
    const when = new Date(at).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
    return `Recording notice confirmed by ${by || "the person who recorded"} · ${when}`;
};
