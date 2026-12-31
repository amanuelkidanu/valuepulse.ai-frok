import { readFileSync } from "fs";
import { resolve } from "path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// the notice dialog is replaced: each test decides whether the person cancels or confirms
const ask = vi.fn();
vi.mock("@modules/collab/recordingNotice", async (importOriginal) => {
    const actual = await importOriginal<typeof import("@modules/collab/recordingNotice")>();
    return { ...actual, askNotice: (...a: Array<unknown>) => ask(...a) };
});

import { NOTICE_STATEMENT, noticeLabel, noticePageUrl, noticeText } from "@modules/collab/recordingNotice";
import { recorder, recordHere } from "@modules/collab/CollabRecordings";
// @ts-expect-error untyped extension module
import * as companionNotice from "../../../../extensions/collab-companion/notice.js";

const repo = resolve(__dirname, "../../../..");
const serverStatement = /NoticeStatement = "([^"]+)"/.exec(
    readFileSync(resolve(repo, "backend/ValuePulse.Backend/Services/Collab/CollabRecordingService.cs"), "utf8"),
)![1];

describe("recording notice wording", () => {
    it("is the same in the app, the Companion and on the server, and never claims consent", () => {
        expect(NOTICE_STATEMENT).toBe(
            "I host this meeting or have the host's permission, and I have told participants it is being recorded and transcribed.",
        );
        expect(companionNotice.NOTICE_STATEMENT).toBe(NOTICE_STATEMENT);
        expect(serverStatement).toBe(NOTICE_STATEMENT);
        for (const t of [NOTICE_STATEMENT, noticeText(), noticeText("https://x.example/recording-notice.html")])
            expect(t.toLowerCase()).not.toMatch(/consent|legal|complian/);
        const page = readFileSync(resolve(repo, "frontend/public/recording-notice.html"), "utf8").toLowerCase();
        expect(page).toContain("does not collect consent");
        expect(page).not.toMatch(/you (have )?consent|legally/);
    });

    it("stands on its own without the link, and the link is the customer's own notice page", () => {
        expect(noticeText()).toContain("recording and transcribing this meeting");
        expect(noticeText()).not.toContain("http");
        expect(noticeText(noticePageUrl("https://collab.example.com"))).toContain(
            "https://collab.example.com/recording-notice.html",
        );
        expect(companionNotice.noticeText()).toBe(noticeText());
        expect(companionNotice.noticePage("https://collab.example.com/")).toBe(
            "https://collab.example.com/recording-notice.html",
        );
        expect(companionNotice.noticePage(undefined)).toBe("");
    });

    it("labels a recording with who confirmed and when, and older recordings with nothing", () => {
        expect(noticeLabel("2026-12-30T14:02:00Z", "Ana Analyst")).toMatch(
            /^Recording notice confirmed by Ana Analyst · /,
        );
        expect(noticeLabel(null, "Ana Analyst")).toBe("");
    });
});

describe("the CollabIQ page recorder", () => {
    let picker: ReturnType<typeof vi.fn>;
    beforeEach(() => {
        ask.mockReset();
        picker = vi.fn().mockRejectedValue(new Error("closed")); // the share picker is closed: nothing more to do
        Object.defineProperty(navigator, "mediaDevices", {
            configurable: true,
            value: { getDisplayMedia: picker, getUserMedia: vi.fn() },
        });
    });
    afterEach(() => {
        recorder.phase = "idle";
    });

    it("never opens the share picker in 10 of 10 attempts when the notice is not confirmed", async () => {
        ask.mockResolvedValue(null);
        for (let i = 0; i < 10; i++) await recordHere({ camera: false, mic: true, title: "Weekly sync" }, () => {});
        expect(ask).toHaveBeenCalledTimes(10);
        expect(picker).not.toHaveBeenCalled();
        expect(recorder.phase).toBe("idle");
    });

    it("blocks meeting notes and huddle notes the same way", async () => {
        ask.mockResolvedValue(null);
        await recordHere(
            { camera: false, mic: true, title: "Call", meeting: { notesTo: "me", language: "auto" } },
            () => {},
        );
        expect(picker).not.toHaveBeenCalled();
    });

    it("opens the share picker once the notice is confirmed", async () => {
        ask.mockResolvedValue({ id: Promise.resolve("n-1") });
        await recordHere({ camera: false, mic: true, title: "Weekly sync" }, () => {});
        expect(picker).toHaveBeenCalledTimes(1);
    });

    it("does not ask again when the caller already has the confirmed notice", async () => {
        await recordHere(
            { camera: false, mic: true, title: "Weekly sync", notice: { id: Promise.resolve("n-2") } },
            () => {},
        );
        expect(ask).not.toHaveBeenCalled();
        expect(picker).toHaveBeenCalledTimes(1);
    });
});

describe("the Companion", () => {
    type Listener = (msg: any, sender: unknown, reply: (r: unknown) => void) => boolean | void;
    let listener: Listener;
    const toOffscreen: Array<any> = [];

    beforeEach(async () => {
        toOffscreen.length = 0;
        vi.stubGlobal("chrome", {
            runtime: {
                onMessage: { addListener: (f: Listener) => (listener = f) },
                sendMessage: async (m: any) => (m.target == "offscreen" && toOffscreen.push(m), { ok: true }),
            },
            storage: {
                local: {
                    get: async () => ({ server: "https://collab.example.com/api", key: "cq_test" }),
                    set: async () => {},
                },
            },
            offscreen: { hasDocument: async () => true, createDocument: async () => {} },
            action: { setBadgeText: () => {}, setBadgeBackgroundColor: () => {} },
        });
        vi.resetModules();
        // @ts-expect-error untyped extension script
        await import("../../../../extensions/collab-companion/background.js");
    });
    afterEach(() => vi.unstubAllGlobals());

    const send = (msg: any) => new Promise<any>((done) => listener(msg, {}, done));

    it("refuses 10 of 10 starts without a confirmed notice and never starts the recorder", async () => {
        for (let i = 0; i < 10; i++) {
            const out = await send({
                type: "start",
                streamId: "s",
                title: "Zoom",
                url: "https://zoom.example/j/1",
                mic: true,
            });
            expect(out.error).toMatch(/notice/i);
        }
        expect(toOffscreen).toHaveLength(0);
        expect((await send({ type: "state" })).state).toBe("idle");
    });

    it("starts with a confirmed notice and passes it to the upload", async () => {
        const out = await send({ type: "start", streamId: "s", noticeId: "n-9", title: "Zoom", url: "u", mic: true });
        expect(out.ok).toBe(true);
        expect(toOffscreen[0]).toMatchObject({ type: "record", noticeId: "n-9" });
    });

    it("asks CollabIQ to record the confirmation with the person's key", async () => {
        const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify({ noticeId: "n-3" }), { status: 200 }));
        expect(await companionNotice.confirmNotice("https://collab.example.com/api", "cq_test", fetch)).toBe("n-3");
        expect(fetch).toHaveBeenCalledWith("https://collab.example.com/api/collab/companion/notice", {
            method: "POST",
            headers: { "X-Collab-Companion": "cq_test" },
        });
        const refused = vi.fn().mockResolvedValue(new Response("{}", { status: 401 }));
        await expect(companionNotice.confirmNotice("https://x", "bad", refused)).rejects.toThrow("key");
    });

    it("the popup's Start button starts disabled and is enabled only by the notice box", () => {
        const dir = resolve(repo, "extensions/collab-companion");
        expect(readFileSync(resolve(dir, "popup.html"), "utf8")).toContain(
            '<button class="primary" id="start" disabled>',
        );
        const popup = readFileSync(resolve(dir, "popup.js"), "utf8");
        expect(popup).toContain('$("start").disabled = !$("noticeOk").checked');
        expect(popup).toContain('if (!$("noticeOk").checked) return');
    });
});
