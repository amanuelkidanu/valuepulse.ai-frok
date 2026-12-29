# Chat: the unread badge and the Threads list use a fixed number of database queries

## User need
Everyone who is signed in to ValuePulse sees the Chat badge in the launcher, and it is recalculated on every refresh and notification. People who belong to many channels (100 is normal in a big team) and open the Threads tab should not wait longer, or load the shared database harder, with every channel they join. Today the badge runs one count query per conversation, and the Threads list runs several queries per thread. The numbers shown are right; the cost grows with the number of channels.

## Cause (for the builder)
All in `backend/ValuePulse.Backend/Services/Collab/CollabChatService.cs`:
- `UnreadTotalAsync` (about lines 622-641): `foreach (var m in mine)` runs `q.CountAsync` once per membership (1 or 2 counts each). Someone in 100 channels costs about 100 round trips per refresh.
- `ThreadsAsync` (about lines 715-720): `foreach (var p in parents)` runs a "last 2 replies" query, and then `DtosAsync` (which itself runs reactions, names, images and repliers queries) for each parent. With up to 40 threads that is well over 100 queries per open of the tab.

## Decision (Ruling)
Ruling: batch the queries and keep every rule the same · why: the owner asked for the smallest fix with no behaviour change; the level rules (all, muted, mentions-only, direct message, Do not disturb) stay exactly as they are and are applied in memory after one grouped query · cost if wrong: if a rule is mis-copied, a badge number is off; the before/after totals tests (they must pass on both the old and the new code) catch this.

Intended shape (builder may choose the exact code):
- Badge: one grouped query over the user's memberships joined to `CollabMessages` (same filter as today: `CreatedAt > LastReadAt`, not own, not deleted, top-level only), grouped by channel, returning the total count and a second conditional count of messages that mention the user (`MentionsAll` or `MentionIds` contains `,userId,`). Then apply the per-channel level in memory: `all`, or a direct message that is not `muted` → total; everything else (muted, mentions-only) → mentions count. The Do-not-disturb early return stays first and still returns 0.
- Threads: fetch the last 2 non-deleted replies for all parent ids in one query (for example, take replies of those parents, newest first, and keep 2 per parent in memory, or a windowed query), then call `DtosAsync` once for all those replies and split the result back per parent, oldest first as today.

## Journey (reproduces the bug)
Use demo data on a local slot. Create channels and messages named "factory-test ..." and remove them at the end. The journey script may add the members and messages through the API or the test harness.
1. As the owner, make 5 test channels `factory-test-batch-1` to `-5`. A second person (`--as 15`, Ana Analyst) is a member of each and posts 2 messages in each; one message per channel mentions the owner. Make 2 of them muted and 1 mentions-only for the owner, and add one direct message from Ana with 2 messages.
2. Open the Chat launcher (CollabIQ) as the owner. Note the badge number and open the Threads tab: note the threads and the latest replies shown.
3. Count the SQL commands one badge refresh (`GET` unread total) and one Threads load issue (SQL command log or interceptor in the test).
4. Add 45 more test channels (50 in total) with the same pattern, then repeat steps 2 and 3.
Before the fix: the badge and the Threads tab show the right values, but the number of SQL commands grows with the number of channels (about 5 before and about 50 after for the badge; the Threads tab grows with the number of threads).
Expected after the fix: same badge number and same Threads content as before the change; the number of SQL commands is the same at 5 and at 50 channels.

## Acceptance criteria
Mirrors `.factory/acceptance.json`. The "before" values are recorded on the unchanged code and compared to the "after" values on the branch.

## Metric
Database commands per badge refresh and per Threads load (constant, not one per channel); p95 time of the unread-total request for a user in 50 or more channels.

## Out of scope
- Any change to which messages count as unread, to the focus rules, or to the Threads list contents and order.
- Caching the badge number, push-based counts, or UI changes.
- The other places in chat that also loop (for example the channel list); a separate ticket if wanted.
- Repairing existing data.

## Risk
None of the owner-approval paths: read-only queries, no auth or access change (the existing channel visibility checks stay), no migration, no settings, no CI, no deletes. The risk is a silent change of a number; it is covered by the same-totals tests that run on both old and new code.
