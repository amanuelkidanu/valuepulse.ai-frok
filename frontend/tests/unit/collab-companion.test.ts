import { readFileSync } from "fs";
import { resolve } from "path";
import { describe, expect, it } from "vitest";
// the Companion extension's own modules (plain browser JavaScript, no build step)
// @ts-expect-error untyped extension module
import { needsPermission, parseServer } from "../../../extensions/collab-companion/hosts.js";

const dir = resolve(__dirname, "../../../extensions/collab-companion");
const manifest = JSON.parse(readFileSync(resolve(dir, "manifest.json"), "utf8"));

describe("Companion: connect to your own CollabIQ address", () => {
    it("accepts a company's own https address and asks Chrome for that one host", () => {
        const p = parseServer(" https://collab.example.com/api/ ");
        expect(p).toEqual({
            server: "https://collab.example.com/api",
            origin: "https://collab.example.com",
            pattern: "https://collab.example.com/*",
        });
        expect(needsPermission(p.origin)).toBe(true);
    });

    it("adds https:// when the scheme is left out and drops the port from the site pattern", () => {
        const p = parseServer("vp.internal.example:8443/api");
        expect(p.server).toBe("https://vp.internal.example:8443/api");
        expect(p.pattern).toBe("https://vp.internal.example/*");
    });

    it("keeps localhost and valuepulse.ai working without a prompt", () => {
        for (const a of [
            "http://localhost:5276",
            "https://localhost:7771",
            "https://app.valuepulse.ai",
            "https://valuepulse.ai",
        ])
            expect(needsPermission(parseServer(a).origin)).toBe(false);
        // look-alikes are not built in
        for (const a of ["https://valuepulse.ai.evil.example", "https://notvaluepulse.ai", "http://app.valuepulse.ai"])
            expect(needsPermission(parseServer(a).origin)).toBe(true);
    });

    it("refuses addresses that are not web addresses", () => {
        expect(parseServer("").error).toBeTruthy();
        expect(parseServer("ftp://files.example.com").error).toBeTruthy();
        expect(parseServer("https://user:pw@collab.example.com").error).toBeTruthy();
        expect(parseServer("https://exa mple.com").error).toBeTruthy();
    });

    it("declares optional host access for any site, and only localhost and valuepulse.ai up front", () => {
        expect(manifest.host_permissions).toEqual([
            "http://localhost/*",
            "https://localhost/*",
            "https://*.valuepulse.ai/*",
        ]);
        expect(manifest.optional_host_permissions).toEqual(["https://*/*", "http://*/*"]);
    });

    it("asks for the site before any other await in the Connect click (Chrome needs the click for the prompt)", () => {
        const popup = readFileSync(resolve(dir, "popup.js"), "utf8");
        const save = popup.slice(popup.indexOf('$("save").onclick'), popup.indexOf('$("start").onclick'));
        const firstAwait = save.indexOf("await ");
        expect(save.indexOf("chrome.permissions.request")).toBeGreaterThan(-1);
        expect(save.slice(firstAwait, firstAwait + 40)).toContain("chrome.permissions.request");
    });
});
