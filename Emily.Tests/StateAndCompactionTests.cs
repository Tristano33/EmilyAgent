using System;
using System.Collections.Generic;
using System.IO;
using Emily.Models;
using Emily.Services.Storage;

namespace Emily.Tests;

public sealed class StateAndCompactionTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "emily_state_" + Guid.NewGuid().ToString("N"));

    public StateAndCompactionTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch { }
    }

    [Fact]
    public void State_cache_persists_baseline_memory_and_session_tokens()
    {
        var store = new JsonProjectStateStore(Path.Combine(_temp, "data"));
        var state = new ProjectStateCache
        {
            ProjectId = "proj1",
            RefactorBaseline = new RefactorBaseline
            {
                SessionId = "ses1",
                Checks = [new VerificationCheck("Tests", "✓ ok", false)]
            },
            ProjectMemory =
            [
                new ProjectMemoryEntry { Kind = "Seguridad", Text = "Hallazgo X resuelto", SessionId = "ses1" }
            ]
        };
        state.SessionTokensUsed["ses1"] = 1234;

        store.Save(state);
        var loaded = store.Load("proj1");

        Assert.NotNull(loaded.RefactorBaseline);
        Assert.Equal("ses1", loaded.RefactorBaseline!.SessionId);
        Assert.Single(loaded.RefactorBaseline.Checks);
        Assert.Single(loaded.ProjectMemory);
        Assert.Equal("Seguridad", loaded.ProjectMemory[0].Kind);
        Assert.Equal(1234L, loaded.SessionTokensUsed["ses1"]);
    }

    [Fact]
    public void Compactor_does_not_compact_short_conversation()
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = ChatMessageRole.User, Text = "hola" },
            new() { Role = ChatMessageRole.Assistant, Text = "hola" }
        };

        Assert.False(SessionCompactor.ShouldCompact(messages, null));
    }

    [Fact]
    public void Compactor_triggers_after_turn_threshold_and_builds_checkpoint()
    {
        var messages = new List<ChatMessage>();
        for (var i = 0; i < SessionCompactor.TurnThreshold; i++)
        {
            messages.Add(new ChatMessage { Role = ChatMessageRole.User, Text = $"petición {i}" });
            messages.Add(new ChatMessage { Role = ChatMessageRole.Assistant, Text = $"respuesta {i}" });
        }

        Assert.True(SessionCompactor.ShouldCompact(messages, null));

        var checkpoint = SessionCompactor.BuildCheckpoint(null, messages);
        Assert.NotNull(checkpoint);
        Assert.Equal(messages.Count - SessionCompactor.RetainedMessages, checkpoint!.LastMessageOffset);
    }
}
