# Work file search and people picker: typed % and _ are searched as plain characters (S12301)

## User need
Someone in Work searching for a file, or in the Share dialog and the @-mention picker looking for a person, expects to see only the files or people whose name (or email) contains exactly what they typed. Today `%` and `_` act as SQL LIKE wildcards, so the lists show the wrong files and people, and in the Share dialog the user can pick the wrong person to share with.

## Bug (how to see it)
`WorkIqService` builds `ILike` patterns directly from the typed text.
- File search, `WorkIqService.cs:498`: `ILike(x.Name, "%" + q.Trim() + "%")`.
- People lookup (`PeopleAsync`, Share dialog and @-mention picker), `WorkIqService.cs:1309`: `ILike` on `u.Name` and `u.Email`.

Symptoms: searching `_` or `%` lists every file / person; `a_b` also matches `axb` (underscore matches any one character, and email addresses with `_` are common). A backslash in the text is also treated as an escape by the database, not as a character.

The audit log (S12232) and the object explorer (S12221) fixed the same defect; the model is `EscapeLike` in `Controllers/AuditLogController.cs:102` with `ILike(col, pattern, "\\")`.

## Journey (reproduces the bug; local app slot, owner session, demo data; test items are named `factory-test ...` and deleted at the end)
Setup: create two files `factory-test a_b` and `factory-test axb` in Work. Make sure two test people exist whose names or emails differ only at the `_` position (for example `factory-test a_b` and `factory-test axb`; create them through the slot's own API, or use the seeded users if the test harness already has such a pair).
1. Sign in, open Work, click the file search box and type `_`.
2. Before the fix: every file is listed. After: only files with a literal underscore in the name (`factory-test a_b`), or none if no such file exists.
3. Type `a_b`. Before: both `factory-test a_b` and `factory-test axb`. After: only `factory-test a_b`.
4. Type `%`. Before: every file. After: only files containing a literal `%`, or none.
5. Open the Share dialog of a file and type `_` in the people box. Before: unrelated people appear. After: only people whose name or email contains a literal underscore.
6. In the same box type `a_b`. Before: the person with `axb` also appears. After: only the literal match.
7. In a document, type `@` followed by `_` (the mention picker): same narrowing as step 5.
8. Regression: search for a normal word (a file name part, a person's first name) and an email fragment such as `@example`; the same results as before are returned. Text with an apostrophe or a backslash returns an empty list or the literal match and does not error. An empty search still lists the usual default results.

Expected at the end: each list narrows to the literal matches only, and ordinary searches behave as before.

## Fix direction (smallest)
Add one small shared static helper (for example `LikePattern.Escape` / `LikePattern.Contains`) that escapes backslash, `%` and `_`, move the logic from `AuditLogController.EscapeLike` into it, and call `ILike(col, pattern, "\\")` at both `WorkIqService` places. The audit log controller uses the shared helper so there is a single copy. No change to which columns are searched, ordering or limits.

## Acceptance criteria
Mirrors `.factory/acceptance.json`.

## Metric
Searches containing `%` or `_` return only files and people that literally contain the typed text (zero false matches in the integration test); no change in results for ordinary searches.

## Out of scope
Changing search semantics (case folding, which columns are searched, ranking), wildcard or regex search as a feature, UI redesign, other `ILike` users outside `WorkIqService` and the audit log (the builder lists any found and reports them rather than widening this ticket).

## Risk
None of the owner-approval paths (no auth, access policy, settings, migrations, CI, deletes). Touches `Services/WorkIq/WorkIqService.cs`, a new shared helper, `Controllers/AuditLogController.cs` (use the helper), and adds tests. Note: the people lookup feeds sharing, but only narrows a candidate list; share permission checks are unchanged.
