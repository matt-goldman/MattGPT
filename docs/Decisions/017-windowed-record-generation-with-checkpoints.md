## ADR-017: Windowed record generation with persisted checkpoints

**Date:** 2026-11-13
**Status:** Accepted
**Related Issues:** [048 — Export conversation summary and in-app notifications](../Backlog/Done/048-export-summary-and-notifications.md) (implements its follow-ups "Rolling / iterative record generation" and, in part, "Structured extraction over prose records")

### Context

A conversation's record (`StoredConversation.Record`) is meant to replace reading the conversation: outcomes, decisions and their reasons, reversals and why, load-bearing or false claims, outputs, open questions. 048 shipped it as a single LLM call over the transcript, under the same 12,000-character prompt budget as the digest, and listed long conversations as out of scope.

In practice, the conversations most worth a record are the long working sessions, and those are exactly the ones that don't fit. When the transcript is over budget, `BuildTranscript` caps each message and replaces the middle of the conversation with an "omitted" marker. The model never sees the middle, so no prompt can make it record what happened there. Reversals are hit hardest: a decision made in the middle and reversed near the end loses its first half.

Two constraints apply:

- **Small local models.** The deployment may be an Ollama model with a few thousand tokens of context, and a prompt that is too long gets silently truncated. A bigger fixed budget is not a fix.
- **Long runs fail.** A long conversation means many LLM calls. A timeout, an out-of-context error or an API restart part-way through shouldn't throw away the work already done. The job queue (`SummaryJobQueue`) is in memory, so a restart loses the job itself.

### Decision

1. **Single pass when the conversation fits.** If the whole transcript, uncut, fits in the record prompt budget (`Record:MaxPromptChars`, default 12,000), the record is generated in one call, as before. 048's follow-up is explicit that a refine chain does worse than a single pass when the conversation already fits. The single-pass path never cuts the transcript any more, because anything that doesn't fit takes the windowed path.

2. **Otherwise, the code reads the conversation in order, one window at a time.** Each call sees the notes so far plus the next window of messages, which is as much as fits in the budget, and returns new notes. The code decides what goes in each call; the model is not given a retrieval tool. A tool-driven loop doesn't bound context growth (every chunk it pulls stays in the conversation), and the small models this exists for are the least reliable tool users.

3. **Notes are typed, append-only, and reference earlier notes, rather than a rolling prose draft.** Each note has an ID assigned by the code (`N1`, `N2`, …), a type (`Context`, `Decision`, `Change`, `Claim`, `Output`, `Problem`, `Question`, `Outcome`), the turn it came from, its text, and optionally the IDs of earlier notes it supersedes. A reversal or correction supersedes the note it replaces, and an answer supersedes the question it answers. Rewriting a whole draft every window erodes early detail and spreads errors that can't be undone (048's concern about refine chains). Appending notes means nothing written is rewritten, and the earlier note is in front of the model when it is reversed. The notes are line-based text (`[DECISION] T12 (supersedes N3): …`), not JSON, because small models write that more reliably than JSON, and it is parsed leniently.

4. **The notes are compacted in the prompt, never in storage.** When the notes outgrow their share of the prompt (40%), the prompt shows a compacted view instead. Superseded notes are dropped first, then note text is shortened, then only the newest notes are kept. The stored notes are never compacted or summarised, so the final record is written from everything.

5. **The record is written from the notes in a final pass.** That call uses the same sections and rules as the single-pass prompt. If even the full notes don't fit in one prompt, the record is rendered from them without the model, grouped into the same sections. This is less readable but loses nothing.

6. **Progress is saved after every window.** The progress is stored as `StoredConversation.RecordProgress`: position (message index plus character offset, so a message longer than a window can be split across windows), the notes, the message count it was started against, and the last error. Writing the finished record clears it in the same update. A failure records the error and leaves the progress in place.

7. **Continuing is the default.** `POST /conversations/{id}/record` continues from a saved checkpoint when there is one. `?regenerate=true` discards it and starts again. The record response has a `Partial` status (with progress counts and the last error), and the UI offers **Continue** and **Start over**. Because the checkpoint is stored, it also survives an API restart, which the in-memory job queue does not.

### Consequences

- Long conversations get records that cover the whole conversation, on any model, at the cost of one LLM call per window plus one to write the record. A model with a large context should be given a larger `Record:MaxPromptChars`, so that more conversations take the single-pass path and the windowed ones need fewer windows.
- A small model that can't follow the note format fails the window rather than storing nothing silently. The error is kept on the checkpoint, so it shows up and the window can be retried.
- A checkpoint is only valid against the conversation it was started on. If the message count changes, generation starts again. Re-importing a conversation replaces the document and discards both the record and any checkpoint (an existing gotcha from 048).
- The deterministic fallback in decision 5 is a structured list, not prose. If it turns up often, the next step is a hierarchical final pass: write each section from its own notes.
- The notes are a typed claim set with supersession, which is the shape 048's "structured extraction" follow-up asked for. They are currently kept only for the life of a generation run. Keeping them after the record is written (for retrieval, or a claim index across conversations) is possible later without changing how they are produced.

### Alternatives Considered

- **Raise the prompt budget.** Fixes it for large-context models only, and silently truncates on small ones. The budget is now configurable, which covers the large-context case without making it the only answer.
- **Give the model a tool to pull chunks as it goes.** Rejected for now (see decision 2). It could be added later as an option for capable models, using the same checkpoint.
- **A rolling prose summary (refine chain), as used for chat sessions (ADR-004).** Rejected for records: erosion of early content and errors that can't be corrected (decision 3). ADR-004's rolling summary is for prompt context, where being lossy is acceptable. A record is meant to be complete.
- **Map-reduce: summarise every window independently, then merge.** Windows can't see each other, so a reversal in a later window can't refer to the decision it reverses. Supersession needs the notes so far to be in view.
- **Keep the progress in memory (on the job) only.** Lost on restart, and the queue already loses jobs on restart. Saving it on the conversation costs one field.
