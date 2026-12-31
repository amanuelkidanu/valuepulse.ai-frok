---
title: "Record any browser meeting with the CollabIQ Companion"
description: "Install the CollabIQ Companion Chrome extension, connect it to valuepulse, and record a Teams, Zoom or Google Meet call with your microphone."
---

The CollabIQ Companion is a Chrome extension. It records a meeting that runs in a browser tab (Teams, Zoom, Google Meet or Jitsi) together with your microphone. No bot joins the call. When you stop, the recording goes to CollabIQ, which writes the transcript and notes.

## Before you start

- Use Google Chrome, version 116 or later, on a desktop computer.
- The meeting must run in a Chrome tab, not in a desktop app.
- Recording other people may need their permission where you are. Before each recording the extension asks you to confirm you told them (see below).

## Install the extension (once)

1. In valuepulse, open **CollabIQ** › **Recordings** and click **Companion**.
2. In the **CollabIQ Companion** dialog, click **Download the extension** and unzip the file.
3. In Chrome, open `chrome://extensions`, turn on **Developer mode**, click **Load unpacked** and pick the unzipped folder.
4. Pin **CollabIQ Companion** to the Chrome toolbar so it's easy to find (click the puzzle-piece icon, then the pin).

![CollabIQ Companion dialog with the download link, the address and Create a key](../images/collabiq/use-the-companion-extension-1.webp)

## Connect it to valuepulse (once)

1. In the **CollabIQ Companion** dialog in valuepulse, click **Create a key**.
2. Click **Copy** to copy the key. The key is shown once. Keep it private: it can upload recordings as you.
3. Note the address shown in the dialog ("paste it in the extension with this address").
4. Click the **CollabIQ Companion** icon in Chrome.
5. Paste the address into **CollabIQ address** and the key into **Companion key**.
6. Click **Connect**.
7. If your company runs valuepulse on its own domain (for example `https://collab.example.com/api`), Chrome asks whether **CollabIQ Companion** may access that site. Click **Allow**. Chrome asks once per site; the extension gets access only to the address you entered. Addresses on `localhost` or ending in `valuepulse.ai` don't need this step.

If the extension says **Can't reach CollabIQ at that address.** or **That key isn't valid.**, check the address and create a new key. If you clicked **Deny** in Chrome's prompt, click **Connect** again and choose **Allow**.

> **Note for IT:** The download is an unpacked extension. To install it for everyone, package it and force-install it with Chrome's `ExtensionInstallForcelist` (or `ExtensionSettings`) policy from a location you host. Each person still allows access to your CollabIQ address once when they connect, and that address must not be in a `runtime_blocked_hosts` policy.

> **Note:** A key only works if your role has the **CollabIQ Companion** permission. Without it, the extension says **That key isn't valid.** Ask an admin to add the permission in **Settings** › **Access Management**.

## Record a meeting

1. Join the meeting in a Chrome tab and keep that tab active.
2. Click the **CollabIQ Companion** icon. Under **Record this tab**, check the tab name.
3. Leave **Include my microphone** ticked so your own voice is recorded.
4. Click **Copy notice** and paste it in the meeting chat (or read it out). **Copy with link** also adds a link to a general notice page on your company's CollabIQ.
5. Tick **I host this meeting or have the host's permission, and I have told participants it is being recorded and transcribed.** **● Start recording** stays disabled until you do, and the box is unticked again for each new recording. CollabIQ keeps your name and the time you confirmed with the recording; see [The recording notice](watch-a-recording.md#the-recording-notice).
6. Click **● Start recording**.
7. The first time, Chrome opens an **Allow the microphone** page. Allow it; Chrome asks once.
8. The popup shows **Recording** and a timer. The tab keeps playing sound while you record.
9. When the meeting ends, click the icon and click **■ Stop and upload**.

The popup shows **Uploading…**. You can close it; the upload continues.

## What happens next

When the upload finishes, the popup says the recording was uploaded and that the transcript and notes are on the way. The recording appears in **CollabIQ** › **Recordings**. If a CollabIQ meeting was running at that time, the recording is linked to it. See [Watch a recording and use its notes](watch-a-recording.md).

Click **Open my recordings** in the popup to go to your recordings.

## Disconnect or revoke the extension

- In the popup, click **Disconnect** to remove the key from this browser.
- In valuepulse, open **Recordings** › **Companion**. Each key shows when it was **Created** and when it was **last used**. Click **Revoke** to stop a key working, for example if you lose the computer.

## Related

- [Record your screen and camera](record-your-screen.md)
- [Join a video meeting](join-a-video-meeting.md): for CollabIQ's own meetings, PulseIQ can take notes without the extension.
