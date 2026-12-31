# Ask across meetings and mail, with every claim cited and checked (CQ-012)

## User need
A person preparing for a customer call wants one answer that combines what was said in a recorded meeting with what
the customer wrote by email ("How many complaints did we discuss, and what deadline did they give us?"). Today they
open the recording and the mailbox separately. The existing "Ask the recording" answers from one transcript only, cites
[m:ss] moments the model writes itself, and nothing checks that the cited moment says what the answer claims. A small
self-hosted model can invent dates, owners and figures; an answer that looks cited but is not is worse than no answer.

## Cause
- No feature reads a recording and the person's email together.
- "Ask the recording" trusts the model's own citations and wording.

## Decision (Ruling)
1. **One endpoint**, `POST /collab/ask` with `{ question, recordingIds? }`: answers from the recordings shared with
   the person (their own, meetings they organised or were invited to, company-wide ones; at most 5 named recordings,
   more is refused with 400; each named recording is checked exactly like opening it, 403/404 otherwise; skipped
   ranges are never read) and from **their own mailbox only**
   (inbox and sent, searched for the question's words). Nobody else's recording or email is loaded, so nothing else can
   be quoted.
2. **Sources in parts**: each transcript in parts of about 90 words (new part at a pause over 20 s), ranked against the
   question with rarer words counting more; at most 8 recording parts and 5 emails go to the model, numbered R1…, E1….
3. **Claims, not prose**: the model returns short claims, each citing source ids with words copied from the source.
4. **Every claim is checked by CollabIQ, not by the model's say-so**:
   - the cited id must exist, and the cited words must be in that source (exactly, or at least 85% of the words in
     order, in which case the source's own words are shown); words cited under the wrong id are cited where they are;
   - a recording citation becomes the exact transcript range (start–end seconds) holding the words; an email citation
     is the message id, sender, subject and the words;
   - every number, month, weekday and name in the claim must be in the cited words (or the email's sender, recipient,
     date or subject). A number is compared as one value however it is written: "twenty five", "twenty-five" and 25
     are the same; "three hundred and five" is 305; thousand, million and billion (and k, m, bn right after a figure)
     are part of the number, so "2.4 million" matches 2,400,000 but not "2.4 billion" or 2.4;
   - the model is then asked, claim by claim, whether the cited words state the claim.
   A claim failing any check is shown marked **[Not supported by your sources]**, without citations. A claim that
   only says the sources don't cover something is kept as such.
5. **Answered or not**: the answer counts as answered only if a supported claim answers the question or one of its
   parts (asked of the model for the whole question and each part). Otherwise it says "Your meetings and mail don't
   answer this." and lists any supported claims as "Related, from your sources".
6. The model is the **"collab-ask"** AI component (AI Models page), so a company can run it on its own model server
   (for example a local open-weight model through an OpenAI-compatible endpoint).

## Journey
1. Nadia asks: "How many complaints from Tidewater did we discuss, and what deadline did they give us by email?"
2. CollabIQ reads the meeting she recorded and her own email, and answers in two lines, each with a citation: the
   meeting moment (30:10–30:19) and the email (message id, sender, the quoted sentence).
3. A claim the sources don't back ("…by Friday") is shown marked as not supported.
4. A colleague who was not in the meeting asks the same question: the answer uses only their own email; nothing from
   the recording appears.

## Acceptance criteria
- Only recordings the person may open and only their own mailbox are read; a named recording they may not open is
  refused (403, or 404 in another company) before any model call, and more than 5 named recordings are refused (400)
  before anything is read.
- Every citation shown resolves to a source passage containing the cited words: a recording id and transcript range,
  or an email message id; no citation to an unknown source is ever shown.
- A claim whose dates, numbers, months, weekdays or names are not in its cited words, or whose cited words don't state
  it, is shown marked not supported and without citations.
- No supported claim that answers the question → "Your meetings and mail don't answer this."
- Unit tests: `CollabCitedAskTests` (fake model). Opt-in check against a real model server:
  `CollabCitedAskLiveModelTests` (`VP_TEST_ASK_URL`, `VP_TEST_ASK_MODEL`, `VP_TEST_ASK_CASES`, `VP_TEST_ASK_OUT`).

## Metric
Share of shown citations that resolve to their source words (target 100%); share of answers with an uncited or
invented material claim not marked unsupported (target 0); questions needing a meeting and an email answered with both.

## Out of scope
- A screen for it (endpoint only in this slice; the recording page keeps "Ask the recording").
- Outlook / Microsoft 365 mailboxes (CollabIQ's own mailbox only), attachments, calendar and chat as sources.
- Several meetings ranked across a long history (the 5 most recent visible recordings are read).

## Risk
- The model checks ("do the cited words state this", "does this answer the question") are made by the same model and
  can be wrong. The word checks are exact for what they compare: quoted words, numbers (as values, including spelled-out
  numbers and thousand/million/billion), months, weekdays and capitalised names. They do not read ordinals ("third"),
  fractions in words ("half") or "dozen", and they cannot catch a change of meaning
  that keeps the same words and figures; those rest on the model's own "states the claim" check.
- A quote crossing two transcript parts is not found, so a true claim can be shown as not supported.
- Ranking by shared words can miss the right part of a long meeting when the question uses different words.
- More model calls per question (one answer, then one or two short checks per claim).
