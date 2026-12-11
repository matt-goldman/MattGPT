# Search

## 2026-12-11 — Benchmark endpoint: `POST /benchmark/chat`, retrieval diagnostics, and two C# traps when extending the retrieval result

**Context:** Adding the scripted benchmark route: answer + run diagnostics (models, tokens, counts,
cap/floor, per-candidate trace, retained conversations), with a per-request run label.
**Observation:** Every `MemoryRetriever.RetrieveAsync` exit now attaches a `RetrievalDiagnostics`
(`Services/RetrievalDiagnostics.cs`) to the `MemoryRetrievalResult`, assembled by `BuildDiagnostics`
from the pooled candidates, the reranked order and the `RetainedBreadth` that `ApplyRetainedBreadth`
and `FilterAndLoadAsync` now return — so cap/floor/top score in the diagnostics are the values actually
applied, not recomputed. `RagService.ChatAsync` carries the token counts and that diagnostics on
`RagChatResponse` (`PromptTokens`/`CompletionTokens`/`Retrieval`); `BenchmarkEndpoints` maps them to
the response DTO. The route is stateless (`session: null`), so the automatic pass always runs except
in ToolsOnly mode, where `Retrieval` is null and the endpoint reports null retrieval fields and empty
arrays. The run label is resolved once per request (`request.RunLabel ?? RAG:BenchmarkRunLabel`) in
`ChatAsync` and handed to retrieval, the search tool (`RunLabel` property, set by `PrepareTools` like
`CurrentQuestion`) and the chat row, so a turn's rows cannot drift apart. `IReranker` gained
`ModelId` (the report of which reranker ran); `CohereCompatibleReranker` reads it from config.
**Gotchas (both bit during implementation):**
1. Adding a positional member to `MemoryRetrievalResult` breaks every deconstruction of it — the
   record's synthesised `Deconstruct` wants all members. `SearchMemoriesTool` was one; add `_, ` or
   use properties.
2. CS0136: a deconstruction inside `RetrieveAsync`'s nested `if`/`catch` blocks cannot reuse a name
   (`breadth`, `conversations`) that the method body declares later — C# forbids nested-scope names
   colliding with an enclosing scope regardless of declaration order. Name them per exit
   (`vectorBreadth`, `fallbackBreadth`, …).
**Pointer:** `src/API/MattGPT.ApiService/Endpoints/BenchmarkEndpoints.cs`,
`Services/RetrievalDiagnostics.cs`, `Services/MemoryRetriever.cs` (`BuildDiagnostics`, `RetainedBreadth`),
`Services/RagService.cs` (`ChatAsync`'s `runLabel` parameter), `src/Common/Contracts/Services/IReranker.cs`
**Tags:** code-path, search, rag, benchmark, gotcha

## 2026-12-11 — Benchmark retrieval rows: where they are logged, what gates them, and the question-vs-search hash

**Context:** Adding per-retrieval benchmark logging for embedding/reranker comparisons (051 Phase 0/3 evidence).
**Observation:** `MemoryRetriever.LogBenchmarkRetrieval` logs one row per `RetrieveAsync` exit — empty hits,
non-reranked, reranked, and reranker-fallback — via `Services/BenchmarkLog.cs`: run label
(`RagOptions.BenchmarkRunLabel`, config `RAG:BenchmarkRunLabel`; **null label = no benchmark rows at all**,
the gate for both retrieval and chat rows; a per-request `runLabel` — `RetrieveAsync`'s parameter, see the
benchmark-endpoint nugget above — overrides the configured one for that turn's rows), SHA-256 lowercase-hex
hashes of the trimmed question and search string, and the candidate conversation ids before/after reranking
(pooled order vs the reranker's output order). No text is logged. The two hashes differ by design:
`QuestionHash` identifies the *user's question* (the turn's stable identity across runs), `SearchHash` the
exact embedded string. `RetrieveAsync` takes an optional `question` for this: `RagService` passes its own
query (auto path — same text); `SearchMemoriesTool` passes the turn's user question via its
`CurrentQuestion` property (set by `RagService.PrepareTools`), since the tool path searches the model's
rewrite. Null `question` falls back to hashing the search string. `BenchmarkLog.Hash` is pinned by a
known-answer test — changing the algorithm orphans every earlier row.
**Pointer:** `src/API/MattGPT.ApiService/Services/MemoryRetriever.cs` (`LogBenchmarkRetrieval`,
`RetrieveAsync`'s `question` parameter), `Services/BenchmarkLog.cs`, `Services/SearchMemoriesTool.cs`
(`CurrentQuestion`), `Services/RagService.cs` (`PrepareTools`), `src/Common/Contracts/RagOptions.cs`
(`BenchmarkRunLabel`)
**Tags:** code-path, search, rag, benchmark, telemetry

## 2026-08-29 — Keyword search semantics differ between the two repository backends

**Context:** Adding `IConversationRepository.SearchTextAsync` (keyword search) alongside the
existing vector search.
**Observation:** The two implementations cannot be made to agree on how bare words combine.
Postgres `websearch_to_tsquery` ANDs unquoted terms; MongoDB `$text` ORs them and relies on
rank ordering to float documents containing more terms. There is no way to get AND semantics
out of `$text` (a query may contain only one `$text` operator). Quoted phrases and `-`
exclusions do behave the same in both, so that is the portable subset the interface promises
and the LLM tool description advertises.
**Pointer:** `src/Common/Contracts/Services/IConversationRepository.cs` (SearchTextAsync remarks),
`src/Infrastructure/MongoDBModule/Services/ConversationRepository.cs`,
`src/Infrastructure/PostgresModule/Services/PostgresConversationRepository.cs`
**Tags:** gotcha, search, cross-backend

## 2026-08-29 — Postgres FTS index only gets used if the expression matches character-for-character

**Context:** Same change; indexing JSONB conversation documents for full-text search.
**Observation:** The GIN index is an *expression* index over
`jsonb_to_tsvector('english'::regconfig, data, '["string"]')`, not a stored column. The
`::regconfig` cast is load-bearing twice: the 2-arg `jsonb_to_tsvector(text, ...)` form is only
STABLE, so it cannot be indexed at all, and any textual difference between the index definition
and the query expression makes the planner ignore the index. Both come from the single
`TextVectorExpression` constant for that reason — inlining it back into either site would be a
silent full-scan regression, not a compile error.
**Pointer:** `src/Infrastructure/PostgresModule/Services/PostgresConversationRepository.cs:20-26`
(constant), `SearchTextAsync`, `EnsureSchemaAsync` (index DDL)
**Tags:** gotcha, search, postgres

## 2026-10-05 — Semantic retrieval goes through MemoryRetriever; remaining source/prompt quirks

**Context:** Splitting `RagService` before adding reranking.
**Observation:** The embed → vector search → MinScore filter → `GetByIdsAsync` pipeline used to be
duplicated in `RagService.AutoRetrieveAsync` and `SearchMemoriesTool`; it is now a single
`MemoryRetriever.RetrieveAsync` used by both, so retrieval changes (e.g. reranking) belong there.
`KeywordSearchMemoriesTool` is the lexical path and does not go through it. Conversation → text
renderings (`ToEmbeddingText`, `ToExcerpt`) live in a `StoredConversation` extension block.
Fixed in the same pass (don't reintroduce): tool sources used to be *overwritten* per invocation
(`LastSources`), losing earlier searches in a turn — they now accumulate in `Sources` and
`RagService` calls `ResetSources()` at the start of each turn; and ToolsOnly used to get
"No relevant memories were found" in its prompt before searching — `BuildMessages` now only says
that when `autoRetrievalRan`.
Still open:
1. `DefaultSystemPrompt` tells the model to use `search_memories` even in `WithPrompt` mode, where
   no tools are offered (the prompt is user-overridable, so it can't simply vary by mode).
2. Keyword-tool scores are rescaled so the best keyword hit is 1.0, so after merging it always
   outranks any cosine hit — the merged source order is not meaningful across the two tools.
**Pointer:** `src/API/MattGPT.ApiService/Services/MemoryRetriever.cs`,
`src/API/MattGPT.ApiService/Extensions/StoredConversationExtensions.cs`,
`src/API/MattGPT.ApiService/Services/RagService.cs` (`ResetToolSources`, `CollectAllSources`, `BuildMessages`),
`KeywordSearchMemoriesTool.cs` (`BuildSources`)
**Tags:** code-path, gotcha, search, rag

## 2026-10-05 — Reranking lives in MemoryRetriever; how a request flows and fails

**Context:** Adding reranking (ADR-012).
**Observation:** Path with `RAG:UseReranking` on: `AiExtensions.AddAiProvider` registers
`AddHttpClient<IReranker, CohereCompatibleReranker>` only when reranking is on →
`MemoryRetriever` takes `IReranker? reranker = null` (MS DI supplies null when unregistered, so a
missing registration silently means vector-only — covered by a container test) →
`RetrieveAsync` asks the vector store for `max(limit, RerankCandidateCount)`, loads *all* candidates,
sends `ToEmbeddingText(RerankDocumentChars)` per candidate → maps reranker indices back onto the
vector hits with `Score` replaced by the relevance score. Any reranker exception (except caller
cancellation) falls back to the vector path with `MinScore`, reusing the already-loaded
conversations. `RerankingEndpoint` is the **full URL including path** on purpose — no path
munging, unlike the OpenAI module's `/v1` append (see pipeline nugget on double `/v1`).
**Gotchas:** scores are on a different scale with reranking on (reranker relevance vs cosine), so
`MinScore`-style tuning and log thresholds don't transfer; keyword-tool results are not reranked.
**Partly superseded (2026-10-07, ADR-016):** the candidate set is now pooled from chunk hits rather
than taken straight from the store, the document is no longer `ToEmbeddingText` per candidate, and the
reranker is asked for the retained breadth rather than the caller's limit. The registration, failure
and scale notes above still hold. See the chunked-retrieval nugget below.
**Pointer:** `src/API/MattGPT.ApiService/Services/MemoryRetriever.cs` (`RetrieveAsync`),
`Services/CohereCompatibleReranker.cs`, `Extensions/AiExtensions.cs` (registration + `ValidateRerankingOptions`)
**Tags:** code-path, search, rag, reranking

## 2026-10-07 — Chunked retrieval: where each stage lives, and what a chunk hit does not carry

**Context:** Implementing ADR-016 (issue 051 phases 1–2): chunk-level vectors, max pooling,
conversation-level reranking, retained breadth, read-time neighbour expansion.
**Observation:** The retrieval path is now: `MemoryRetriever.RetrieveAsync` asks the store for
`conversationCandidates * ChunkCandidateMultiplier` **chunk** hits (the store's `limit` counts chunks,
not conversations — easy to misread) → `PoolByConversation` (max, keeping every matched ordinal) →
rerank one document per conversation → `ApplyRetainedBreadth` (count cap `max(limit,
RetainedConversations)` plus a relative floor) → `Build` expands each retained conversation's matched
ordinals via `ConversationChunker.Expand`.
The load-bearing design choice: **a stored chunk carries only its address** (conversation id, ordinal,
message range, strategy), never its text. Chunk text is recomputed by re-chunking the loaded
conversation, which is why `ConversationChunker` must stay deterministic and why neighbour expansion
is possible at all. The consequence is that a conversation edited after embedding can have ordinals
that no longer line up; `Expand` drops an out-of-range ordinal rather than clamping it, because a
neighbour of a non-existent chunk is an unrelated chunk.
**Gotchas:**
1. `IVectorStore.UpsertAsync` **replaces** a conversation's points (it deletes first). Adding a store
   that merges instead would silently leave chunks of the previous strategy in the index, and they
   would keep matching.
2. The rerank document is now record → digest → stitched matched chunks (ADR-016), so a conversation
   with a record no longer sends its message content to the reranker at all. If reranking quality
   drops, look here first — it is a deliberate ADR choice, not an accident.
3. `RetainedRelativeScore` is applied in the non-reranked path too, *after* `MinScore`, so a hit can
   clear `MinScore` and still be dropped for being far below the best hit.
4. Pinecone cannot delete by metadata filter on serverless indexes; its store tries the filter and
   falls back to deleting ids by ordinal, which can leave stale chunks if a conversation shrinks by
   more than `PruneOrdinalsAhead` (64) chunks.
**Pointer:** `src/API/MattGPT.ApiService/Services/MemoryRetriever.cs`,
`Services/ConversationChunker.cs`, `src/Common/Contracts/Models/ConversationChunk.cs`,
`src/Common/Contracts/Services/IVectorStore.cs`
**Tags:** code-path, gotcha, search, rag, chunking

## 2026-10-07 — Chunking strategy is corpus-wide state, not just a setting

**Context:** Same change. Requirement 12 of issue 051: a mixed-strategy corpus must be detectable.
**Observation:** `RAG:ChunkingStrategy` cannot be changed without re-embedding: vectors built under
different strategies are not comparable and nothing about a vector says which produced it. So the
strategy and chunk count are written onto each conversation (`StoredConversation.
EmbeddedChunkingStrategy`, `EmbeddedChunkCount`) by `UpdateEmbeddingStateAsync` in the same update
that sets `Embedded` — deliberately one write, so a conversation is never `Embedded` without its
provenance. `GET /conversations/diagnostics` groups embedded conversations by strategy and raises an
issue when there is more than one key or the key is not the configured strategy ("Unknown" = embedded
before this existed). `POST /conversations/reembed` resets conversations **and chat sessions**: the
bulk embed run skips `ConversationSource.ChatSession` (ADR-013), so resetting only conversations
would leave the session projections on the old strategy — a mixed corpus by construction.
**Pointer:** `src/API/MattGPT.ApiService/Endpoints/ConversationsEndpoints.cs` (`reembed`,
`diagnostics`), `IConversationRepository.ResetEmbeddingStateAsync`,
`IChatSessionRepository.ResetEmbeddingStateAsync`
**Tags:** gotcha, search, rag, chunking, operations

## 2026-12-10 — Embedding-model provenance: where it is recorded and checked, and what it misses

**Context:** Logging a warning when the query's embedding model differs from the stored vectors' model.
**Observation:** The model is recorded per *conversation* (`StoredConversation.EmbeddedModelId`), next to
the chunking strategy in the same `UpdateEmbeddingStateAsync` write — not in the vector-store payload,
which would have meant changing five stores and still having no value on existing points. Both sides
read the model from the generator's `EmbeddingGeneratorMetadata.DefaultModelId` (`GetModelId()`), not
from `LLM:EmbeddingModelId`: with an Aspire Ollama connection the model comes from the connection string,
and the config fallback is the *chat* model. The check runs in `MemoryRetriever.Build`, so it covers every
retrieval path (reranked, non-reranked, reranker fallback) but only conversations that were retained and
loaded. Null stored model (embedded before this existed) is aggregated into one warning; a provider that
reports no model skips the check entirely. Not covered: `GET /search` (`SearchEndpoints.SemanticSearchAsync`)
calls the vector store directly and never loads conversations, so it does not warn.
`ConversationChunkerTests.Exchange_GroupsAUserTurnWithTheTurnsThatFollowIt` was already failing before this change.
**Pointer:** `src/API/MattGPT.ApiService/Services/MemoryRetriever.cs` (`WarnOnEmbeddingModelMismatch`),
`Extensions/EmbeddingGeneratorExtensions.cs`, `Services/EmbeddingService.cs`
**Tags:** search, rag, provenance, gotcha

## 2026-12-10 — Qdrant keeps one collection per vector dimension (changing embedding model)

**Context:** Re-embedding with a model of a different dimension failed: a Qdrant collection's vector size
is fixed at creation, and the store only ever created `conversations` once.
**Observation:** `QdrantVectorStore` now resolves the collection from the vector length: the legacy
`conversations` collection while its size matches (so existing installs need no re-embed), otherwise
`conversations_{dims}`. Upsert/search target that collection; `DeleteAsync` and `GetPointCountAsync` span
every `conversations*` collection, which is what drains the old collection as a re-embed runs.
Ruled out: dropping and recreating the collection on a mismatch — one embed with a wrong model would
discard every user's vectors. Searching with a dimension that has no collection returns `[]` with a
warning instead of throwing. Two models with the *same* dimension still share a collection; the
`EmbeddedModelId` mismatch warning (nugget above) is what catches that. Old empty collections are not
dropped automatically. Postgres deliberately differs: it throws on a dimension mismatch
(`PostgresVectorStore.EnsureSchemaAsync`); Weaviate/Azure/Pinecone were not checked for this.
**Pointer:** `src/Infrastructure/QdrantModule/Services/QdrantService.cs` (`FindCollectionAsync`,
`EnsureCollectionAsync`)
**Tags:** search, qdrant, gotcha, operations
