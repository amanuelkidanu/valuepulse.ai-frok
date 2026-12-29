# Chat: editing or deleting an already-deleted message is refused

## User need
People who chat in channels and threads need the "N replies" count and the Threads list to be right, and need a message they deleted to stay gone (out of search and out of what agents are told). Today a repeated delete (double click, retry after a timeout, two tabs, a direct API call) lowers the thread's reply count a second time, and an edit of a deleted message puts the deleted text back into the search index and sends it to agents as an edit.

## Cause (for the builder)
`CollabChatService.EditAsync` (`backend/ValuePulse.Backend/Services/Collab/CollabChatService.cs`) loads the message with `m.Id == id` and no `!m.Deleted` check, unlike `ReactAsync` and `PinAsync`. Both `PATCH` (edit) and `DELETE chat/messages/{id}` in `CollabController` go through it.
- Delete again: `parent.ReplyCount = Math.Max(0, parent.ReplyCount - 1)` runs on every call.
- Edit after delete: `Body` changes, then `agentEvents.OnSourceEditedAsync` and `_index.Queue(msg.Id)` fire for deleted text.

## Decision (Ruling)
Ruling: a second delete, and any edit, of a deleted message answers 404 "Message not found." (same as react and pin) · why: smallest change, one consistent rule, no new response shape · cost if wrong: a retried delete shows a harmless "not found" instead of silent success; the UI already removes the message from view on the first success.

## Journey (reproduces the bug)
Use demo data on a local slot; create a channel and messages named "factory-test ..." and remove them at the end.
1. Open Chat (CollabIQ), pick a test channel, post a parent message "factory-test thread".
2. Open its thread and post 3 replies. The thread header reads "3 replies".
3. Delete one reply from the message menu. The header reads "2 replies".
4. Replay the same delete request for that message id (same `DELETE /api/collab/chat/messages/{id}`, sent a second time, e.g. from the browser's network panel or the journey script).
5. Reload the thread / channel.
Before the fix: the header reads "1 reply" although 2 replies are visible, and the parent shows the wrong count in the channel.
Expected after the fix: the second request answers 404, the header still reads "2 replies", the parent in the channel list still reads "2 replies", and the thread stays in the Threads list.

Second journey (edit after delete): after step 3, send an edit (`PATCH` the same id with new text). Expected: 404, the deleted reply stays absent, its text is not findable in chat search.

## Acceptance criteria
Mirrors `.factory/acceptance.json`. Each item is shown on a local slot, signed in as the owner (and `--as 13` for the permission item).

## Metric
Count of chat requests that hit a deleted message (404s) rather than silently changing data; zero threads whose stored reply count differs from their live replies.

## Out of scope
- Repairing reply counts already wrong in existing data (a separate data fix, if wanted).
- Changing the chat UI, adding an undo, or changing who may edit or delete (own messages only stays).
- Edit or delete of messages in other places (wiki, work comments, recording comments).

## Risk
None of the owner-approval paths: no auth or access change (the existing own-message and channel-visibility checks stay, and still run first for live messages), no migration, no settings, no CI, no new data deletion. It makes an already-deleted message harder to change.
