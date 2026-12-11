# Chat (streaming, sessions)

## 2026-12-11 — Where token usage lives in M.E.AI responses, and the benchmark chat row

**Context:** Adding per-turn benchmark logging (run label + question hash + prompt tokens) to chat.
**Observation:** `ChatResponseUpdate` has **no** `Usage` property in M.E.AI 11.1.0. Non-streaming usage is
`ChatResponse.Usage` (`UsageDetails`, `InputTokenCount` = prompt tokens). Streaming usage arrives as a
`UsageContent` (an `AIContent`) inside `update.Contents` — confirmed in the OpenAI adapter's
`FromOpenAIStreamingChatCompletionAsync` — and only if the provider reports it at all (OpenAI-compatible
servers gate it on `stream_options.include_usage`). `RagService.StreamStats.Observe` now picks up
`UsageContent.Details.InputTokenCount`; `RagService.LogBenchmarkChat` logs the row via
`Services/BenchmarkLog.cs`, gated on `RagOptions.BenchmarkRunLabel` (empty = no benchmark rows anywhere).
The streaming row is logged after the stream loop even when the answer is empty; failed streams log none.
**Tags:** code-path, chat, streaming, telemetry, gotcha

## 2026-10-06 — Every exit from the stream producer must complete the channel; "empty reply + sources" means a clean, text-less stream

**Context:** Diagnosing an empty assistant reply with sources shown, against llama.cpp via the OpenAI module with `ChatOptions.Reasoning` set.
**Observation:**
1. `RagService.ChatStreamAsync` reads a `Channel` that `ProduceStreamChunksAsync` writes. Any `catch` that logs without `TryComplete` leaves the consumer awaiting forever (the request hangs, no sources). All exits now go through `FailStream` or `Complete` — keep it that way when adding catch blocks.
2. Sources are written only after the LLM stream ends normally, so "empty bubble + sources" can't be an exception path. It means the stream yielded no `TextContent`. Likely cause: a reasoning model whose output is all reasoning — llama.cpp sends it as `reasoning_content`, which the OpenAI SDK may not surface (unverified) as `TextReasoningContent` — or a token-limit stop. The producer now logs update count, finish reason, reasoning chars and content types, and emits an `error` chunk instead of sources.
3. Errors reach the UI as an SSE `event: error` (the 200 has already been sent), from both the producer and the endpoint's own try/catch. The client maps it to `ErrorChatEvent`.
**Also:** sessions were never completed or embedded (defect 049). Fixed 2026-10-06; see the session memory nugget below.
**Pointer:** `src/API/MattGPT.ApiService/Services/RagService.cs` (`ProduceStreamChunksAsync`, `FailStream`, `StreamStats`), `Endpoints/ChatEndpoints.cs` (`/chat/stream`), `src/UI/MattGPT.ApiClient/Services/ChatService.cs`
**Tags:** gotcha, chat, streaming, llama.cpp, reasoning

## 2026-10-06 — How a chat session becomes memory (049 / ADR-013), and the traps around it

**Context:** Fixing defect 049.
**Path:**
1. Completion = status flip only. `ChatSessionService.GetOrCreateAsync` → `CompleteOtherActiveSessionsAsync` (new chat) + `ChatSessionMemorySignal.Notify()`. The idle path is `ChatSessionMemoryService.SweepAsync` → `CompleteIdleSessionsAsync`. Neither bumps `UpdatedAt` (otherwise the idle sweep would reorder the sidebar).
2. `ChatSessionLifecycleService` (hosted, `ChatSessionLifecycleService.cs`) runs `SweepAsync(retryErrors:false)` at startup, every `Chat:SweepInterval`, or when signalled. `EmbedProcessingService` runs it with `retryErrors:true` before the conversation embed.
3. `ChatSessionMemoryService.StoreAsync`: summary (`SummarisationService.GenerateSummaryAsync` over the projection) → `StoredConversation.FromChatSession` → `UpsertAsync` → `EmbeddingService.EmbedOneAsync` → `UpdateMemoryStateAsync` (guarded on Completed + message count).
4. Retrieval: `RagService.PrepareTools` / `AutoRetrieveAsync` pass the session id as `excludeConversationId`. `ChatSource.From` takes the kind from the loaded conversation's `Source`.
**Traps:**
- A projection's `ConversationId` must stay a bare GUID. Qdrant point ids must be UUIDs, so prefixing (`chat-…`) breaks Qdrant.
- Projections are written as `Summarised` (even with a null summary) so the bulk summariser (`GetByStatusAsync(Imported)`) never touches them. `EmbeddingService.EmbedAsync` skips them by `Source`.
- Any new conversation *browse* query must exclude `Source == ChatSession` (Postgres: promoted `source` column), or sessions show up twice in the sidebar.
- `ChatSessionStatus` needed `[JsonStringEnumConverter]` for the same jsonb_set number/string reason as the pipeline nugget. Any enum written via `jsonb_set` or `||` must carry it.
**Tags:** code-path, gotcha, chat, embedding, postgres

## 2026-12-09 — Deleting a conversation: one id covers imports and chat sessions; the memory sweep can resurrect a deleted session

**Context:** Adding delete to the chat sidebar/header and the diagnostics table.
**Path:** `DELETE /conversations/{id}` → `ConversationDeletionService.DeleteAsync`. The id is either an import's `ConversationId` or a session GUID; a session's projection uses the same bare GUID as its `ConversationId`, and vectors are keyed on it too, so one id removes all three (vectors → projection/import doc → session). Ownership is checked by loading both docs and comparing `UserId`; a mismatch is reported as 404, not 403.
**Ordering:** vectors are deleted first, so a failure leaves the visible doc in place and the delete can be retried. Deleting docs first would leave vectors that are still retrieved (`MemoryRetriever` keeps hits whose doc can't be loaded) and that no visible conversation owns.
**Race:** `ChatSessionMemoryService.StoreAsync` upserts the projection and vectors *before* `UpdateMemoryStateAsync`. If the session is deleted in between, that run would re-create orphans. It now treats `!applied && GetByIdAsync == null` as "deleted mid-store" and removes what it wrote. Imports have a similar but narrower window in the bulk embed loop (vectors upserted for a doc deleted after the batch was fetched); not handled.
**Gotcha:** Postgres `GetByIdAsync` returns null for a row that fails to deserialize (see the pipeline nugget), so such a row 404s on delete even though diagnostics lists it (diagnostics uses a field projection).
**Pointer:** `src/API/MattGPT.ApiService/Services/ConversationDeletionService.cs`, `ChatSessionMemoryService.StoreAsync`, `src/UI/MattGPT.Web/Components/DeleteConversationDialog.razor`
**Tags:** code-path, gotcha, chat, deletion, embedding

## 2026-12-09 — Checking UI deletes headlessly: the closed dialog keeps the title in the DOM; a second ChatSidebar instance is a red herring

**Context:** The user reported that deleted conversations stay in the chat sidebar until a refresh. I tried to reproduce it headlessly and couldn't (direct load or nav-menu, sidebar or header delete, import or session, open or not, with or without `@rendermode` on `ChatSidebar`).
**Traps:**
- `DeleteConversationDialog` keeps the closed `<dialog>` and its "“Title”" text in the DOM, so `getByText(title)` still finds the title after a successful delete. Count sidebar rows (`div.group` with the text) instead. I misread several runs this way.
- With `@rendermode InteractiveServer` on `ChatSidebar` (inside the already interactive Chat page), logging showed **two** interactive sidebar instances, and `@ref` pointed at only one. That looks like the bug but isn't: the visible list still updated with and without the directive.
**How to drive it:** Podman runtime: `DOTNET_ASPIRE_CONTAINER_RUNTIME=podman aspire run --non-interactive` from `Orchestration/MattGPT.AppHost`. `aspire describe --non-interactive` lists URLs. `aspire resource webfrontend restart` does **not** rebuild, so `dotnet build src/UI/MattGPT.Web` first. Playwright: `npm i playwright-core` in a scratch dir, launch with `executablePath: '/usr/bin/chromium'`. Postgres password: `podman exec <pg> printenv POSTGRES_PASSWORD`, then `psql -h localhost`. Volumes are persistent (real data), so insert labelled throwaway rows to delete.
**Tags:** gotcha, ui, blazor, testing, deletion
