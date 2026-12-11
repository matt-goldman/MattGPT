# 000 - Delete First

**Date:** 2026-12-12    
**Status:** Accepted    
**Related Issues:**     

### Context

**IMPORTANT:** Consider this decision before any other decision and before evaluating any work.

Technical debt compounds. Whenever we fix a bug or add a feature, we default to adding code. However, often workarounds can accumulate massive structures on top of them, and we end up maintaining and supporting code that's built on top of a workaround that's no longer needed. Additionally, requirements change, and we are under no obligation to maintain any backward compatibility.

Before starting any work, we should ask the question, can this be solved by deleting something?

### Decision

The default position is always to remove. Absolutely, under no circumstances, should we arbitrarily remove code; rather, the point is that unless and until proven otherwise, our default assumption is that the problem we are being asked to fix is the result of the presence of something unneccessary. Our first priority is to identify what that is, and remove it.

#### Held loosely

This opinion should not be defended. It is simply the default; in the presence of evidence to the contrary this opinion should be discarded. It is neither a law nor even a mantra, simply a sensible default.

The point is to start from here, check this first. If it doesn't hold, that's fine, move on and add code as we would normally.

### Consequences

Care must be taken here. While we strive to build modular solutions that are loosely coupled, we must of course identify dependencies before removing things. Additionally, when removing tests considered redundant, they should be sensible evaluated. For example, a test that exists to protect code (which is the majority of unit tests; their purpose is to ensure future developers working on this code, including ourselves, don't break something inadvertently) can be safely removed if the code it protects is also being removed. However, a test that expresses business language or functional requirements should be given more care and attention; we will need to identify whether the _functionality_ is still required, which may mean stopping work and asking relevant stakeholders.

Equally, anyone drafting backlog items must take care to identify requirements that are no longer required wherever possible, and when practical include notes to that effect in the backlog item. This is of course not always possible, in these cases it is the resposnibility of the SME, PO, or whoever is drafting the issue, to respond in a timely manner.

### Alternatives Considered

The alternative is to continue adding and accumulating code indiscrimantely. This leads to sprawl which in turn leads to lower maintainability which in turn leads to bugs and lost velocity.

The goal is to keep things simple.

The role of senior engineers is to write code that junior engineers cannot write, not code that they cannot read.
