# Connected MCP servers: an empty or cut-off reply shows a plain error

Ticket S12271. Bug fix. Market research (Scout) was not run for this fix; none is needed for a defect.

## User need
A user who has connected a custom MCP server (Connectors screen) asks PulseIQ to use one of its tools. If the server ends its reply early or answers with an empty body, the user needs to be told "the server did not answer", not given an empty "successful" result or a JSON parser message. Admins and developers who run their own MCP servers need an error that points at their server.

## What happens today (the bug)
`McpClient.RequestAsync` (`backend/ValuePulse.Backend/Services/Connectors/McpClient.cs`) has two quiet failure paths:
1. **Event-stream reply ends early.** The stream closes before the event with our id arrives and nothing is buffered. `message` stays null and the method returns null. `CallToolAsync` then returns an empty string, which `ConnectorService.CallAsync` hands to the agent as a successful empty tool result. `ListToolsAsync` returns an empty list, and `ConnectorService.ToolsAsync` stores it in `ToolsJson`, so the connector's tools stay hidden until a manual refresh.
2. **JSON reply with an empty body** (for example 200 or 202 with no content). `JsonNode.Parse("")` throws a `JsonException`, and its text ("The input does not contain any JSON tokens...") is shown as `TOOL ERROR: ...`.

## Journey (reproduces the bug; same journey proves the fix)
Test server: a tiny local HTTP listener (or a handler injected into the client) on the slot that answers `initialize` normally, then:
- Server A answers `tools/call` and `tools/list` with `text/event-stream` containing only a comment line (`: keepalive`) and then closes.
- Server B answers `tools/call` and `tools/list` with `200` and an empty body.

1. Sign in on the app slot, open **Connectors** and add a custom MCP server pointing at Server A (name it `factory-test mcp early-close`).
2. Open PulseIQ, ask it to use a tool of that connector (the tool name is hard-coded in the test server; tools are listed via a handler that answers `tools/list` properly before the broken call, or the call is made by name).
3. Before the fix: the answer shows an empty tool result (or no text). After the fix: the answer shows `TOOL ERROR: The MCP server ended its reply to tools/call without an answer`.
4. On the Connectors screen, press refresh/test on the connector. Before: it shows success with 0 tools and caches the empty list. After: it shows the plain error text on the connector (`LastError`), the earlier tool list (if any) is kept, and nothing empty is cached.
5. Repeat steps 1 to 4 with Server B (empty body). Before: `The input does not contain any JSON tokens...`. After: the same plain "ended its reply ... without an answer" message.
6. Control: a normal MCP server (replies with JSON or an event stream that carries the answer) still lists tools and returns tool text exactly as before.
7. Delete the `factory-test` connectors at the end.

Expected at the end: for a server that gives no answer, the user reads "The MCP server ended its reply to <method> without an answer"; for a working server nothing changes.

## Design (smallest fix)
In `RequestAsync`, after reading the reply:
- if the body is empty or whitespace, do not parse it; treat it as no answer;
- if `message` is null, or has neither `result` nor `error`, throw `InvalidOperationException($"The MCP server ended its reply to {method} without an answer")`;
- a reply with `error` keeps the existing `MCP <method> failed: ...` message; a reply with `result` (including `{ "tools": [] }`, a genuinely empty tool list) is unchanged.
- Because `ListToolsAsync` now throws on a failed list, `ConnectorService.ToolsAsync` never reaches the line that stores `ToolsJson`, so an empty list from a failed list is not cached. A server that really has zero tools still gets `[]` stored.
- `NotifyAsync` (`notifications/initialized`) does not read a body and is not changed; an empty 202 there stays fine.
- For testability, add an optional `HttpClient` (or `HttpMessageHandler`) constructor parameter to `McpClient`, defaulting to today's shared static client, so production behaviour is the same.

## Acceptance criteria
Mirrors `.factory/acceptance.json`. See that file; summary:
- A1/A2: `CallToolAsync` throws the clear message for an event stream with only a comment line, and for a 200 with an empty body (failing test first, in `ValuePulse.Backend.IntegrationTests`).
- A3/A4: same for `ListToolsAsync`, and `ToolsAsync` leaves `ToolsJson` untouched after the failure.
- A5: a whitespace-only body and a 202 with no content give the same message, not a parser message.
- A6: nearby behaviour is unchanged: a JSON reply, an event stream with the answer, an event stream whose last event has no trailing blank line, a JSON-RPC `error`, a real `{ "tools": [] }`, a 401 and a non-2xx status.
- A7/A8: on the Connectors screen and in PulseIQ, the plain error is shown for a broken server and a working server is unaffected (recorded in the UI, before and after).

## Metric
Tool results from custom MCP servers that are empty or show a JSON parser message: zero. Count of `TOOL ERROR: ... without an answer` messages gives admins a signal of which servers misbehave.

## Out of scope
- Retrying a failed call, or changing timeouts.
- Changing the built-in Google and Microsoft connectors.
- Changing how real tool errors (`isError`) or JSON-RPC errors are worded.
- Redesigning the Connectors screen.

## Risk
Paths touched: `McpClient.cs` (and its tests). No auth, access policy, secrets, settings, migrations, CI or deployment change. The 401 and sign-in path is left as it is. Owner approval is not required.
