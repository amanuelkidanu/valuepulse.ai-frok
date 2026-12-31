# CollabIQ meeting notes: honest data statement, your own speech-to-text server, your own domain, and a recording notice

## User need
An IT owner who runs CollabIQ on their own infrastructure wants meeting notes for calls held in Teams, Zoom, Meet or
CollabIQ, and needs to know exactly where meeting audio goes. Today:
- The README says that with a self-hosted model "prompts, answers, files and data never leave your network, including on
  an air-gapped setup". That is not true for meetings: recording audio is always sent to OpenAI's speech-to-text API.
- Speech-to-text is hard-coded to `https://api.openai.com/v1/audio/transcriptions`, so an organisation cannot point it
  at a transcription server it runs itself. Recordings whose audio is over 25 MB (about 1¾ hours) are not transcribed.
- The CollabIQ Companion browser extension can only reach `localhost` and `*.valuepulse.ai`, so a company running
  CollabIQ on its own domain cannot connect it.
- Anyone can start recording a meeting with one click. Nothing asks the person to confirm they may record and have told
  the other participants, and nothing records who confirmed it.

## Cause
- README wording written for chat and documents, not checked against the recording pipeline.
- `CollabRecordingService.TranscribeAsync` and `AiAudioController.Transcribe` build the request to OpenAI directly; the
  25 MB request limit is enforced by refusing the job.
- The extension's `manifest.json` lists fixed `host_permissions`; the extension source is only shipped as a zip.
- Recording start (Companion popup, the CollabIQ page recorder, meeting and huddle notes) has no notice step, and the
  upload endpoints accept any recording.

## Decision (Ruling)
1. **README**: say plainly that meeting and recording audio is sent to OpenAI's speech-to-text service unless a
   compatible transcription server you run is configured. Make no on-premises or air-gapped claim for meetings.
2. **Configurable speech-to-text**: one `SpeechToText` client used by recordings and spoken questions, configured by
   `Transcription:BaseUrl` (default `https://api.openai.com/v1`), `Transcription:Model`, `Transcription:QuestionModel`
   and an optional `Transcription:ApiKey`. Defaults keep today's behaviour (OpenAI, `whisper-1` for recordings,
   `gpt-4o-mini-transcribe` for questions, existing OpenAI key settings). Any server that implements the OpenAI
   `/audio/transcriptions` API can be used; with a non-OpenAI base URL no key is required.
3. **Long recordings**: audio over the per-request limit (`Transcription:MaxRequestBytes`, default 25 MB) is re-encoded
   with ffmpeg to 16 kHz mono Opus and split into chunks of `Transcription:ChunkSeconds` (default 600 s). Each chunk is
   transcribed, and its segments are shifted by the chunk's start time and joined in order. A failed chunk fails the job
   (no silent gaps). ffmpeg is added to the API image.
   - **Cuts at pauses**: a fixed 600 s cut lands mid-sentence, and the words either side of it were lost or garbled.
     Each cut is now placed at the quietest 0.4 s in the 30 s before the chunk length (measured on the decoded audio),
     so a chunk is never longer than `ChunkSeconds` and speech is not cut in two. Audio with no pause in that window is
     cut at the chunk length, as before.
   - **Long recordings on your own server**: a 60-minute Companion recording is about 15 MB, under the 25 MB limit, so
     it was sent as one request; a slower self-hosted server could not answer within the 10-minute request limit. With
     a non-OpenAI `Transcription:BaseUrl`, audio longer than `ChunkSeconds` (or, length unknown, over 1 MB) is also
     split. The request limit is now a setting, `Transcription:TimeoutSeconds` (default 600, as before); a request that
     runs over fails with a message naming the part and the setting. Spoken PulseIQ questions keep their own, shorter
     limit, `Transcription:QuestionTimeoutSeconds` (default 90, as before). A server that cannot be reached fails the
     part with "could not be reached"; the server address and ffmpeg's own output go to the server log only. With OpenAI nothing changes: audio is split only
     when it is over the size limit.
4. **Companion on your own domain**: the extension source moves into the repository at `extensions/collab-companion/`.
   It keeps `localhost` and `*.valuepulse.ai` as built-in hosts and declares optional host access; when you connect to
   another address, Chrome asks once for access to that one site. The zip in `frontend/public/downloads/` is rebuilt
   from the source by `extensions/collab-companion/build.sh`.
5. **Recording notice** (user-confirmed notice, not participant consent): before any recording starts (Companion,
   CollabIQ page recorder, meeting notes, huddle notes), the person must tick: "I host this meeting or have the host's
   permission, and I have told participants it is being recorded and transcribed." The step offers a one-click copy of
   a standard notice that stands on its own, optionally with a link to a static participant notice page served by the
   customer's CollabIQ (`/recording-notice.html`, no meeting data). Confirming calls the server, which records the
   signed-in person and the server time; the upload must carry that confirmation, which is attached to the recording
   once. The library, the recording page and the notes document show "Recording notice confirmed by NAME, DATE".

## Journey
1. Admin sets `Transcription__BaseUrl=http://stt.internal:8000/v1` (and `Transcription__Model` as the server expects).
2. A user opens a Zoom meeting in a Chrome tab, clicks the Companion, and sees the notice step. "Start recording" is
   disabled until the box is ticked. They click "Copy notice", paste it in the meeting chat, tick the box, and start.
3. A 2-hour meeting is recorded and uploaded. Its audio is over 25 MB; CollabIQ splits it, sends each part to the
   configured server, and the transcript runs from 0:00 to 2:00:00 with correct times.
4. In CollabIQ › Recordings the recording shows "Recording notice confirmed by Ana Analyst, 30 Dec 2026, 14:02". The
   notes document has the same line.
5. A company on `collab.example.com` connects the Companion: Chrome asks to allow access to that site; after allowing,
   the key is checked and recording works.

## Acceptance criteria
- README states where meeting audio goes today and makes no air-gapped or on-premises claim for meetings.
- No hard-coded OpenAI transcription URL remains in the backend; with no `Transcription:*` settings the request goes to
  `https://api.openai.com/v1/audio/transcriptions` with the same model and key as before.
- With `Transcription:BaseUrl` set to another server and no key, requests go there without an `Authorization` header.
- Audio over the request limit is transcribed in chunks; every chunk is sent once; segment times are offset by each
  chunk's start; a failing chunk fails the recording with a clear message.
- Cuts fall in pauses: a sentence that runs across the chunk length comes back whole and exactly once; no chunk is
  longer than `ChunkSeconds`.
- With a self-hosted server, an hour-long recording under 25 MB is sent in parts, not as one request; with OpenAI it is
  still one request. A request that takes longer than `Transcription:TimeoutSeconds` fails with that setting named.
- The Companion connects to any https (or http) origin the user enters after the user allows that site; `localhost`
  and `*.valuepulse.ai` work without a prompt. The zip is rebuilt from source in the repository.
- No recording can start in the Companion, the page recorder, meeting notes or huddle notes until the notice box is
  ticked; the copy-notice button copies standard text that makes sense without the link.
- `POST /collab/recordings` and `POST /collab/companion/recordings` refuse a recording without a valid notice
  confirmation of the same person (not older than 24 hours, not used before). The recording stores who confirmed and
  when (server time); the library, recording page and notes document show it.
- A confirmation is used once even when two uploads with it arrive at the same time: it is taken for one recording in
  its own save before any file is stored, and the other upload is refused ("already used"). If the upload then fails,
  the confirmation is given back, so a retry works.
- A recording whose start time is more than 5 minutes before the confirmation is refused ("This recording started
  before the recording notice was confirmed"). The 5 minutes allow for clock differences and the page recorder, which
  confirms while the browser's share picker opens. The start time comes from the client, so this is a consistency
  check, not proof.
- Product copy says "notice confirmed", never "consent" or that the notice is legally sufficient.

## Metric
- 0 hard-coded speech-to-text URLs; transcription of audio over 25 MB succeeds instead of failing (was: always failed).
- 100% of new recordings carry a notice confirmation (who, when).

## Out of scope
Packaging a local speech-to-text server or model with the install; speaker labels; desktop-app capture; participant
consent collection or legal advice; per-country notice rules; any change to how notes are written.

## Risk
- Chunk cuts look for a pause in the 30 s before the chunk length; in audio with no pause there (music, constant
  crosstalk) a cut can still fall inside a word.
- The pause search decodes the audio once more with ffmpeg (seconds for an hour of audio).
- Chunking needs ffmpeg on the API host (added to the image; a bare-metal install must install it). Without it, audio
  over the limit fails with a message saying ffmpeg is needed.
- The notice is a statement by the person recording; CollabIQ cannot verify participants were told.
- Recordings made before this change have no notice record and show none.
- The Companion's optional host access means Chrome shows a permission prompt the first time a custom address is used.
  IT can force-install the extension by policy, but each person still allows access to the CollabIQ address once when
  they connect.
