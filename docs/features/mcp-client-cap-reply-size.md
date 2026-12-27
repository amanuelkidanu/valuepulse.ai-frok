# Connected MCP servers: a tool reply is size-limited and clipped with a visible note

Ticket S12272. Bug fix (severity medium). Market research (Scout) was not run for this fix; none is needed for a defect.

## User need
A user who has connected a custom MCP server (Connectors screen) asks PulseIQ to use one of its tools. When the tool returns a very large document, the user needs a prompt answer that says plainly the result was cut, not a slow, expensive or failed answer. Admins who run the ValuePulse server need one connector not to be able to use unbounded memory.

## What happens today (the bug)
`McpClient.RequestAsync` (`backend/ValuePulse.Backend/Services/Connectors/McpClient.cs`) reads a connected server's reply with no limit:
1. JSON reply: `res.Content.ReadAsStringAsync` reads the whole body into memory.
2. Event-stream reply: the `data:` lines are appended to a `StringBuilder` with no ceiling; an endless stream (or one huge event) is read until the 60 s timeout.
3. `CallToolAsync` joins all text content, and `ConnectorService.CallAsync` returns it to the agent as is. Only error messages are clipped (300 characters).

The built-in agent tools already cap what they return (`AgentToolCaps.ReadPrefixAsync`, `FitJson`), so third-party connector results are the one path left without a limit. Effect for the user: a slow, costly or failed PulseIQ answer; for the server: memory growth per call.

## Journey (reproduces the bug; same journey proves the fix)
Test server: a small local HTTP listener on the slot that answers `initialize` normally and `tools/list` with one tool `factory_test_long_text`, then answers `tools/call`:
- Server A: JSON reply whose text content is about 1 MB of readable text (numbered lines, so the end can be told from the start).
- Server B: `text/event-stream` that never stops sending `data:` lines (a never-ending event) until the client disconnects.
- Server C (control): a normal short reply.

1. Sign in on the app slot, open **Connectors**, add a custom MCP server pointing at Server A named `factory-test mcp long-reply`.
2. Open PulseIQ and ask it to call `factory_test_long_text` and show what came back.
3. Before the fix: the whole 1 MB reaches the agent (the answer is slow, large or fails on context size). After the fix: the answer shows the start of the text and ends with `(cut: result longer than 256 KB)`; the last numbered line of the server's text is not shown.
4. Repeat with Server B (`factory-test mcp endless-reply`). Before: the call runs until the 60 s timeout while memory grows. After: it ends at once with the plain error `TOOL ERROR: The MCP server's reply to tools/call is longer than 2 MB, so it was not read`. The listener sees the connection closed.
5. Control (Server C, and any server whose reply is under the limits): the answer is the same as before, with no note.
6. Delete the `factory-test` connectors at the end.

Expected at the end: a long result is shown cut and says so; an endless or giant reply is refused quickly with a plain message; a normal reply is unchanged.

## Design (smallest fix)
Two limits, because half a JSON document cannot be parsed:
- **Raw reply limit, 2 MB (hard).** `RequestAsync` reads the body through a bounded reader (`AgentToolCaps.ReadPrefixAsync` for the JSON case; for the event stream, a bounded stream or a running byte count over the lines read). It never reads more than the limit plus one byte. If the reply is longer, it throws `InvalidOperationException("The MCP server's reply to <method> is longer than 2 MB, so it was not read")` (shown as `TOOL ERROR: ...` by `ConnectorService.CallAsync`) and stops reading. This also bounds `initialize` and `tools/list`, which then fail with the same plain message (a failed list is not cached; see the S12271 behaviour).
- **Result text limit, 256 KB.** `CallToolAsync` clips the joined text with `AgentToolCaps.FitJson(text, 256 * 1024)` and, when it cut, appends `\n(cut: result longer than 256 KB)`. The note is added after the cut and is not counted in the 256 KB, so the returned text is at most 256 KB plus the note. A `TOOL ERROR: ` prefix is kept ahead of the text.
- Both numbers are named constants on `McpClient`, so the one place to change them is clear. No setting or screen is added.
- Event stream: stop reading as soon as the answer with our id arrives (already so) or the limit is passed. Events with other ids count toward the limit.
- `ConnectorService.CallAsync` needs no change; the clipping is in `CallToolAsync` so every caller (including the `get_me` check) benefits.
- A genuinely 2 MB+ reply is refused rather than cut: a connector that must return more should page its results. The message says so in plain words.

## Acceptance criteria
Mirrors `.factory/acceptance.json`:
- A1: a JSON reply with text over 256 KB (but under 2 MB) returns text within 256 KB that ends with the cut note (failing test first, `ValuePulse.Backend.IntegrationTests`, local listener).
- A2: the same for an event-stream reply that carries the answer.
- A3: a reply over 2 MB (JSON) fails with the plain message, and the listener shows no more than the limit plus one buffer was read.
- A4: a never-ending event stream ends quickly with the same message (test ends in seconds, not the 60 s timeout) and the connection is closed.
- A5: text over the cap made of multi-byte characters is cut on a character boundary (valid text, no broken character).
- A6: nearby behaviour unchanged: a short reply, a reply of exactly 256 KB (no note), `isError` prefix, `resource_link` text, `structuredContent` fallback, JSON-RPC `error`, 401, non-2xx status, the "ended its reply without an answer" error from S12271, an empty `tools/list` list.
- A7: in PulseIQ, a connector call returning ~1 MB shows the start of the text and the cut note (recorded in the UI, before and after).
- A8: in PulseIQ, an endless connector reply shows the plain error fast, and a normal connector still answers as before (recorded).

## Metric
Connector tool results delivered to the agent larger than 256 KB plus the note: zero. Peak server memory for a connector call is bounded (about 2 MB of reply text per call).

## Out of scope
- Paging or streaming large results to the user, or a per-connector or per-company size setting.
- Changing the timeout, retries, or how real tool errors and JSON-RPC errors are worded.
- The built-in Google and Microsoft connectors (they have their own clipping) and the built-in agent tools.
- Redesigning the Connectors screen or the PulseIQ answer layout.

## Risk
Paths touched: `McpClient.cs` and its tests only. No auth, access policy, secrets, settings, migrations, CI or deployment change; 401 and sign-in handling are left as they are. Owner approval is not required.

## Ruling
Ruling: two limits (2 MB raw, 256 KB text) instead of one 256 KB raw cap · a cut JSON body cannot be parsed, so a 256 KB raw cap would turn every 300 KB result into a parse error rather than a clipped result with a note, which is what the ticket asks the user to see · cost if wrong: the numbers are constants, easy to change.
