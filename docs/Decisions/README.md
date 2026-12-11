# Architecture Decision Records

Significant architectural decisions made during development of MattGPT.

| ADR | Title |
|-----|-------|
| [ADR-001](001-use-microsoft-extensions-ai-abstraction.md) | Use Microsoft.Extensions.AI abstraction |
| [ADR-002](002-chat-ui-approach-blazor-vs-openwebui.md) | Chat UI approach: Blazor vs OpenWebUI |
| [ADR-003](003-rag-pipeline-v2-embed-from-content.md) | RAG pipeline v2: embed from content |
| [ADR-004](004-multi-turn-chat-rolling-summary-strategy.md) | Multi-turn chat rolling summary strategy |
| [ADR-005](005-tool-calling-rag-retrieval-evaluation.md) | Tool-calling RAG retrieval evaluation |
| [ADR-006](006-defer-attachment-import-until-zip-support.md) | Defer attachment import until zip support |
| [ADR-007](007-cloud-provider-selection.md) | Cloud provider selection |
| [ADR-008](008-optional-authentication-strategy.md) | Optional authentication strategy |
| [ADR-009](009-conversation-search-approach.md) | Conversation search approach — semantic vector search |
| [ADR-012](012-reranking-via-cohere-compatible-api.md) | Reranking via a Cohere-compatible rerank API |
| [ADR-013](013-chat-sessions-as-conversation-projections.md) | Chat sessions enter memory as conversation projections |
| [ADR-014](014-opt-in-digest-generation-on-import.md) | Opt-in digest generation on import (supersedes part of ADR-003) |
| [ADR-015](015-in-app-notifications-persisted-and-polled.md) | In-app notifications: persisted per user, polled by the web app |
| [ADR-016](016-the-conversation-is-the-unit-of-retrieval.md) | The conversation is the unit of retrieval, not of answer composition |
| [ADR-017](017-windowed-record-generation-with-checkpoints.md) | Windowed record generation with persisted checkpoints |

To add a new ADR, copy [000-template.md](000-template.md) and fill in all sections.

---

← [Documentation home](../index.md)
