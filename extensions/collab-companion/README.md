# CollabIQ Companion (Chrome extension)

Records any meeting in a browser tab (Teams, Zoom, Google Meet, Jitsi), with your microphone and no bot in the call.
When you stop, it uploads to your organisation's CollabIQ: the video is saved in WorkIQ, and CollabIQ writes the
transcript and notes.

Install locally: chrome://extensions → Developer mode → Load unpacked → pick this folder.
Connect: CollabIQ › Recordings › Companion → create a key → paste it in the extension with the address shown there
(locally http://localhost:5276). `localhost` and `*.valuepulse.ai` work at once; for any other address Chrome asks you
to allow access to that one site when you click Connect (optional host permission).

Build the download: `./build.sh` writes `frontend/public/downloads/collab-companion.zip` from this folder.
Tests: `frontend/tests/unit/collab-companion.test.ts`.
