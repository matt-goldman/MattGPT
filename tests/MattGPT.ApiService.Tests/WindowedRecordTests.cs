using MattGPT.ApiService;
using MattGPT.ApiService.Services;
using MattGPT.Contracts.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MattGPT.ApiService.Tests;

/// <summary>ADR-017: windowed record generation with persisted checkpoints.</summary>
public class WindowedRecordTests
{
    private static StoredMessage Msg(string role, string text, int i)
        => new() { Id = $"m{i}", Role = role, ContentType = "text", Parts = [text] };

    /// <summary>A conversation of <paramref name="count"/> alternating messages of about <paramref name="chars"/> characters each.</summary>
    private static StoredConversation Long(string id, int count, int chars) => new()
    {
        ConversationId = id,
        Title = $"Title {id}",
        LinearisedMessages = [.. Enumerable.Range(0, count).Select(i =>
            Msg(i % 2 == 0 ? "user" : "assistant", $"Message {i}: " + string.Join(' ', Enumerable.Repeat("word", chars / 5)), i))],
    };

    private static SummarisationService Service(FakeConversationRepository repo, IChatClient client, int maxPromptChars)
        => new(repo, client, NullLogger<SummarisationService>.Instance, embedder: null,
            Options.Create(new RecordOptions { MaxPromptChars = maxPromptChars }));

    private static string LastPrompt(IEnumerable<ChatMessage> messages) => messages.Last().Text;

    private static bool IsNotesPrompt(string prompt) => prompt.TrimEnd().EndsWith("Notes:", StringComparison.Ordinal);

    // ── Windows ─────────────────────────────────────────────────────────────

    [Fact]
    public void NextWindow_TakesWholeMessagesUpToTheBudget_AndSaysWhereToResume()
    {
        var messages = new List<StoredMessage> { Msg("user", "aaaa", 0), Msg("assistant", "bbbb", 1), Msg("user", "cccc", 2) };

        var window = RecordNotes.NextWindow(messages, new RecordPosition(0, 0), budget: 40)!;

        Assert.Equal("[T1] user: aaaa\n[T2] assistant: bbbb\n", window.Text);
        Assert.Equal(new RecordPosition(2, 0), window.Next);
        Assert.Equal((1, 2), (window.FirstTurn, window.LastTurn));
    }

    [Fact]
    public void NextWindow_SplitsAMessageTooLongForAnyWindow_AndLosesNothing()
    {
        var text = string.Join(' ', Enumerable.Range(0, 400).Select(i => $"w{i}"));
        var messages = new List<StoredMessage> { Msg("user", text, 0) };

        var pieces = new List<string>();
        var position = new RecordPosition(0, 0);
        while (RecordNotes.NextWindow(messages, position, budget: 300) is { } window)
        {
            Assert.True(window.Text.Length <= 300, $"Window of {window.Text.Length} chars exceeds the budget.");
            pieces.Add(window.Text);
            position = window.Next;
        }

        Assert.True(pieces.Count > 1);
        Assert.Contains("[T1, continued] user: ", pieces[1]);

        var rebuilt = string.Concat(pieces.Select(p => p
            .Replace("[T1, continued] user: ", "")
            .Replace("[T1] user: ", "")
            .Replace(RecordNotes.ContinuesSuffix, "")
            .TrimEnd('\n')));
        Assert.Equal(text, rebuilt);
    }

    [Fact]
    public void NextWindow_SkipsToolTraffic_AndReturnsNullAtTheEnd()
    {
        var messages = new List<StoredMessage>
        {
            Msg("user", "question", 0),
            Msg("tool", "file contents", 1),
            Msg("assistant", "answer", 2),
        };

        var window = RecordNotes.NextWindow(messages, new RecordPosition(0, 0), budget: 1_000)!;

        Assert.DoesNotContain("file contents", window.Text);
        Assert.Contains("[T3] assistant: answer", window.Text);
        Assert.Null(RecordNotes.NextWindow(messages, window.Next, budget: 1_000));
    }

    // ── Parsing ─────────────────────────────────────────────────────────────

    [Fact]
    public void ParseNotes_ReadsTypeTurnSupersessionAndText_Leniently()
    {
        var response = """
            Here are my notes:
            [DECISION] T12: Chose PostgreSQL over MongoDB because the data is relational.
            - **[CHANGE] T40 (supersedes N3)**: Switched back to MongoDB; joins were not needed.
            2. [claim] T7 — The assistant said X is thread-safe.
               It is not; see the correction later.
            [QUESTION]: Should the cache be per user?
            """;

        var (notes, saidNone) = RecordNotes.ParseNotes(response);

        Assert.False(saidNone);
        Assert.Equal(4, notes.Count);
        Assert.Equal(new RecordNotes.ParsedNote(RecordNoteType.Decision, 12, [], "Chose PostgreSQL over MongoDB because the data is relational."), notes[0] with { Supersedes = [] });
        Assert.Equal(RecordNoteType.Change, notes[1].Type);
        Assert.Equal(["N3"], notes[1].Supersedes);
        Assert.Equal("The assistant said X is thread-safe. It is not; see the correction later.", notes[2].Text);
        Assert.Equal(RecordNoteType.Question, notes[3].Type);
        Assert.Null(notes[3].Turn);
    }

    [Fact]
    public void ParseNotes_None_IsNothingToNote()
    {
        var (notes, saidNone) = RecordNotes.ParseNotes("NONE");

        Assert.Empty(notes);
        Assert.True(saidNone);
    }

    [Fact]
    public void Append_AssignsIdsInOrder_AndDropsReferencesToNotesThatDontExist()
    {
        var notes = new List<RecordNote>();
        RecordNotes.Append(notes, [new(RecordNoteType.Decision, 1, [], "first")]);
        RecordNotes.Append(notes, [new(RecordNoteType.Change, 5, ["N1", "N99"], "second")]);

        Assert.Equal(["N1", "N2"], notes.Select(n => n.Id));
        Assert.Equal(["N1"], notes[1].Supersedes!);
    }

    // ── Notes view ──────────────────────────────────────────────────────────

    [Fact]
    public void NotesView_ShowsEverything_WhenItFits_WithSupersessionBothWays()
    {
        var notes = new List<RecordNote>();
        RecordNotes.Append(notes, [new(RecordNoteType.Decision, 1, [], "Use A")]);
        RecordNotes.Append(notes, [new(RecordNoteType.Change, 9, ["N1"], "Use B instead")]);

        var view = RecordNotes.NotesView(notes, budget: 10_000);

        Assert.Contains("N1 [DECISION] T1: Use A (superseded by N2)", view);
        Assert.Contains("N2 [CHANGE] T9 (supersedes N1): Use B instead", view);
    }

    [Fact]
    public void NotesView_CompactsToFitTheBudget_DroppingSupersededThenOldest_ButNeverChangesTheNotes()
    {
        var notes = new List<RecordNote>();
        RecordNotes.Append(notes, [new(RecordNoteType.Decision, 1, [], "Superseded decision " + new string('x', 300))]);
        RecordNotes.Append(notes, [new(RecordNoteType.Change, 2, ["N1"], "Replacement")]);
        for (var i = 0; i < 40; i++)
            RecordNotes.Append(notes, [new(RecordNoteType.Claim, i + 3, [], $"Claim {i} " + new string('y', 300))]);

        var view = RecordNotes.NotesView(notes, budget: 2_000);

        Assert.True(view.Length <= 2_000, $"View is {view.Length} chars.");
        Assert.DoesNotContain("Superseded decision", view);
        Assert.Contains("Claim 39", view);
        Assert.Contains("earlier notes are not shown", view);
        Assert.Equal(42, notes.Count);
        Assert.StartsWith("Superseded decision", notes[0].Text);
    }

    // ── Rendering without a model ───────────────────────────────────────────

    [Fact]
    public void RenderWithoutModel_GroupsIntoSections_AndShowsWhatWasSuperseded()
    {
        var notes = new List<RecordNote>();
        RecordNotes.Append(notes, [new(RecordNoteType.Context, 1, [], "Building a CLI")]);
        RecordNotes.Append(notes, [new(RecordNoteType.Decision, 2, [], "Use Python")]);
        RecordNotes.Append(notes, [new(RecordNoteType.Change, 8, ["N2"], "Switched to Go for static binaries")]);
        RecordNotes.Append(notes, [new(RecordNoteType.Question, 9, [], "Which licence?")]);
        RecordNotes.Append(notes, [new(RecordNoteType.Outcome, 10, [], "Prototype works")]);

        var record = RecordNotes.RenderWithoutModel(notes);

        Assert.Contains("## Context\n- Building a CLI (turn 1)", record);
        Assert.DoesNotContain("## Decisions", record); // its only decision was superseded
        Assert.Contains("- Switched to Go for static binaries (turn 8)", record);
        Assert.Contains("Earlier: Use Python (turn 2). Later superseded", record);
        Assert.Contains("## Open questions\n- Which licence? (turn 9)", record);
        Assert.Contains("## Outcome\n- Prototype works (turn 10)", record);
    }

    // ── The service ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ShortConversation_IsRecordedInOneCall_WithNoCheckpoint()
    {
        var repo = new FakeConversationRepository();
        repo.Seed([Long("c1", count: 4, chars: 100)]);
        var calls = 0;
        var client = new FakeChatClient(_ => { calls++; return new ChatResponse(new ChatMessage(ChatRole.Assistant, "## Context\n- x")); });

        var result = await Service(repo, client, maxPromptChars: 12_000).GenerateRecordAsync("c1");

        Assert.Equal(1, calls);
        Assert.Equal("## Context\n- x", result.Record);
        Assert.Empty(repo.RecordProgressUpdates);
    }

    [Fact]
    public async Task LongConversation_IsReadInWindows_CheckpointedAfterEach_ThenWrittenFromTheNotes()
    {
        var repo = new FakeConversationRepository();
        var conversation = Long("c1", count: 30, chars: 600);
        repo.Seed([conversation]);

        var notesPrompts = new List<string>();
        string? composePrompt = null;
        var client = new FakeChatClient(messages =>
        {
            var prompt = LastPrompt(messages);
            if (IsNotesPrompt(prompt))
            {
                notesPrompts.Add(prompt);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, $"[DECISION] T{notesPrompts.Count}: decision {notesPrompts.Count}"));
            }

            composePrompt = prompt;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "## Decisions\n- all of them"));
        });

        var result = await Service(repo, client, maxPromptChars: 6_000).GenerateRecordAsync("c1");

        Assert.True(notesPrompts.Count > 1, "Expected more than one window.");
        Assert.All(notesPrompts, p => Assert.True(p.Length <= 6_000, $"Notes prompt of {p.Length} chars exceeds the budget."));
        Assert.Equal(notesPrompts.Count, repo.RecordProgressUpdates.Count);

        // Every message was read, and the notes so far were carried into each later window.
        for (var i = 0; i < 30; i++)
            Assert.Contains(notesPrompts, p => p.Contains($"Message {i}:"));
        Assert.Contains("N1 [DECISION] T1: decision 1", notesPrompts[1]);

        Assert.NotNull(composePrompt);
        Assert.Contains($"N{notesPrompts.Count} [DECISION]", composePrompt);
        Assert.Equal("## Decisions\n- all of them", result.Record);
        Assert.Null(conversation.RecordProgress);
    }

    [Fact]
    public async Task InterruptedRun_SavesItsProgress_AndTheNextRunContinuesFromIt()
    {
        var repo = new FakeConversationRepository();
        var conversation = Long("c1", count: 30, chars: 600);
        repo.Seed([conversation]);

        var notesCalls = 0;
        var failOnCall = 3;
        var client = new FakeChatClient(messages =>
        {
            var prompt = LastPrompt(messages);
            if (!IsNotesPrompt(prompt))
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "## Record"));

            notesCalls++;
            if (notesCalls == failOnCall)
                throw new HttpRequestException("context length exceeded");
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, $"[CLAIM] T1: claim {notesCalls}"));
        });
        var service = Service(repo, client, maxPromptChars: 6_000);

        var ex = await Assert.ThrowsAsync<RecordInterruptedException>(() => service.GenerateRecordAsync("c1"));

        Assert.IsType<HttpRequestException>(ex.InnerException);
        var saved = conversation.RecordProgress!;
        Assert.Equal(2, saved.WindowsProcessed);
        Assert.Equal(["N1", "N2"], saved.Notes.Select(n => n.Id));
        Assert.Equal("context length exceeded", saved.LastError);
        Assert.Equal(saved.NextMessageIndex, ex.ProcessedMessages);
        Assert.Null(conversation.Record);

        // The next run picks up at window 3 with the notes it already had.
        failOnCall = -1;
        var callsBefore = notesCalls;
        var result = await service.GenerateRecordAsync("c1");

        Assert.Equal("## Record", result.Record);
        Assert.Null(conversation.RecordProgress);
        var resumedWindows = notesCalls - callsBefore;
        var freshRun = Long("c2", count: 30, chars: 600);
        Assert.True(resumedWindows < CountWindows(freshRun, 6_000), "The resumed run re-read windows it had already read.");
    }

    [Fact]
    public async Task Restart_DiscardsTheCheckpoint()
    {
        var repo = new FakeConversationRepository();
        var conversation = Long("c1", count: 30, chars: 600);
        conversation.RecordProgress = new RecordProgress
        {
            NextMessageIndex = 29,
            TotalMessages = 30,
            WindowsProcessed = 7,
            Notes = [new RecordNote { Id = "N1", Type = RecordNoteType.Claim, Text = "stale" }],
        };
        repo.Seed([conversation]);
        var prompts = new List<string>();
        var client = new FakeChatClient(messages =>
        {
            prompts.Add(LastPrompt(messages));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, IsNotesPrompt(LastPrompt(messages)) ? "[CLAIM] T1: fresh" : "## Record"));
        });

        await Service(repo, client, maxPromptChars: 6_000).GenerateRecordAsync("c1", restart: true);

        Assert.Contains("Message 0:", prompts[0]);
        Assert.Contains("Part 1 of the conversation", prompts[0]);
        Assert.DoesNotContain(prompts, p => p.Contains("stale"));
    }

    [Fact]
    public async Task Checkpoint_TakenAgainstADifferentMessageList_IsDiscarded()
    {
        var repo = new FakeConversationRepository();
        var conversation = Long("c1", count: 30, chars: 600);
        conversation.RecordProgress = new RecordProgress { NextMessageIndex = 20, TotalMessages = 25, WindowsProcessed = 5 };
        repo.Seed([conversation]);
        var prompts = new List<string>();
        var client = new FakeChatClient(messages =>
        {
            prompts.Add(LastPrompt(messages));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, IsNotesPrompt(LastPrompt(messages)) ? "[CLAIM] T1: x" : "## Record"));
        });

        await Service(repo, client, maxPromptChars: 6_000).GenerateRecordAsync("c1");

        Assert.Contains("Message 0:", prompts[0]);
    }

    [Fact]
    public async Task UnreadableNotes_StopTheRun_RatherThanSilentlyNotingNothing()
    {
        var repo = new FakeConversationRepository();
        var conversation = Long("c1", count: 30, chars: 600);
        repo.Seed([conversation]);
        var client = new FakeChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "This part discusses some things.")).Wrap());

        var ex = await Assert.ThrowsAsync<RecordInterruptedException>(() => Service(repo, client, maxPromptChars: 6_000).GenerateRecordAsync("c1"));

        Assert.Contains("could not be read", ex.Message);
        Assert.Equal(0, conversation.RecordProgress!.WindowsProcessed);
    }

    [Fact]
    public async Task NotesTooLongForOnePrompt_AreRenderedWithoutTheModel()
    {
        var repo = new FakeConversationRepository();
        repo.Seed([Long("c1", count: 30, chars: 600)]);
        var composeCalls = 0;
        var client = new FakeChatClient(messages =>
        {
            if (!IsNotesPrompt(LastPrompt(messages)))
            {
                composeCalls++;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "## Record"));
            }
            var lines = Enumerable.Range(0, 5).Select(i => $"[OUTPUT] T2: output {i} " + new string('z', 150));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Join('\n', lines)));
        });

        var result = await Service(repo, client, maxPromptChars: 6_000).GenerateRecordAsync("c1");

        Assert.Equal(0, composeCalls);
        Assert.Contains("## Outputs", result.Record);
        Assert.Contains("assembled directly from notes", result.Record);
    }

    private static int CountWindows(StoredConversation conversation, int maxPromptChars)
    {
        var windows = 0;
        var position = new RecordPosition(0, 0);
        var budget = maxPromptChars - RecordNotes.NotesPromptOverhead(conversation) - 20;
        while (RecordNotes.NextWindow(conversation.LinearisedMessages, position, budget) is { } w)
        {
            windows++;
            position = w.Next;
        }
        return windows;
    }
}

internal static class ChatResponseTestExtensions
{
    /// <summary>A handler that always returns <paramref name="response"/>.</summary>
    public static Func<IEnumerable<ChatMessage>, ChatResponse> Wrap(this ChatResponse response) => _ => response;
}
