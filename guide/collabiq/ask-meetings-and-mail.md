---
title: "Ask across your meetings and mail"
description: "Get one answer from your meeting recordings and your email, with every claim cited and checked."
---

Ask a question that needs both a meeting and an email, such as "How many complaints did we discuss, and what deadline
did the customer give us?". CollabIQ answers from the recordings you can open and your own email, and cites each part
of the answer.

## Before you start

This is available to integrations and administrators through the CollabIQ API (`POST /collab/ask` with
`{"question": "…"}`, optionally `"recordingIds": ["…"]` with up to 5 recordings); it does not have its own screen yet. To ask one recording
only, use **Ask** on the recording page (see [Watch a recording](watch-a-recording.md)).

## What is used

- Recordings you can open: your own, recordings of meetings you organised or were invited to, and recordings shared
  with the company. Parts of a recording that were skipped (trimmed) are never used.
- Your own CollabIQ mailbox: your inbox and sent mail. Other people's email is never read.

## Read the answer

- Each line of the answer ends with citation numbers. A recording citation gives the moment (for example 30:10–30:19)
  and the exact words said; an email citation gives the sender, the subject and the exact words.
- A line marked **[Not supported by your sources]** is something the sources don't back up (for example a date or a
  person that isn't in the cited words). Don't rely on it.
- "Your meetings and mail don't answer this." means nothing you can see answers the question. Lines listed under
  **Related, from your sources** are true to their source but are not an answer.

## Which AI model answers

The answer is written and checked by the **CollabIQ Ask Meetings and Mail** component on the AI Models page. Unless
your administrator changes it, that component uses the hosted model configured for it, so the question and the
transcript parts and emails it uses are sent to that model's provider. Your administrator can point it at a model
server your organisation runs, so questions, transcripts and email stay on your own servers.
