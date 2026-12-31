using Nova.Core.Commands;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.AI.GenericAgent;
using Nova.Server.Execution.Contacts;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Xunit;

namespace Nova.Tests;

public class ContinueChatPermissionTests
{
    private sealed class ChatFakeDevice : IDeviceCommandGateway
    {
        public List<(string Command, Dictionary<string, string> Args)> Sent { get; } = new();
        public void EnsureOnline(string deviceId) { }

        public Task<NovaCommandResult> SendAsync(
            string deviceId,
            string commandType,
            Dictionary<string, string>? arguments,
            CancellationToken cancellationToken = default)
        {
            var args = arguments is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(arguments, StringComparer.OrdinalIgnoreCase);
            Sent.Add((commandType, args));

            if (commandType == "computer.inspect_accessibility")
            {
                return Task.FromResult(new NovaCommandResult
                {
                    Success = true,
                    Message = """
                    [
                      {"role":"AXTextField","title":"Search","description":"Search chats","value":"","x":100,"y":80,"width":200,"height":30,"actions":[]},
                      {"role":"AXStaticText","title":"Om Choubey","description":"Om Choubey","value":"Om Choubey","x":500,"y":60,"width":200,"height":24,"actions":[]},
                      {"role":"AXTextArea","title":"Type a message","description":"Message","value":"","x":500,"y":820,"width":400,"height":36,"actions":[]},
                      {"role":"AXButton","title":"Send","description":"Send message","value":"","x":920,"y":820,"width":50,"height":36,"actions":["AXPress"]},
                      {"role":"AXButton","title":"Delete chat","description":"Delete","value":"","x":920,"y":120,"width":80,"height":30,"actions":["AXPress"]}
                    ]
                    """
                });
            }

            return Task.FromResult(new NovaCommandResult { Success = true, Message = "ok" });
        }
    }

    [Fact]
    public void SessionResolver_DefaultConfirmationDoesNotGrantContinueChat()
    {
        var session = new SessionState
        {
            SessionId = "s1",
            Pending = new PendingPrompt
            {
                Status = "NeedsConfirmation",
                OriginalGoal = "message Om Choubey hello",
                WantsContinueChat = false,
                ActiveContact = "Om Choubey",
                ActiveApp = "WhatsApp"
            }
        };

        var req = new NovaAgentRequest { Goal = "yes", SessionId = "s1" };
        var res = SessionResolver.ApplyFollowUp(session, req);

        Assert.False(res.Cancelled);
        Assert.True(req.Confirm);
        Assert.Null(session.ContinueChat); // Plain "yes" on normal message does NOT auto-approve future messages.
    }

    [Fact]
    public void SessionResolver_GrantsScopedContinueChatWhenRequestedInGoalOrConfirmationReply()
    {
        // Case 1: Original goal requested continue-chat, then user confirmed with plain "yes".
        Assert.True(SessionResolver.RequestsContinueChat("open WhatsApp and continue chatting with Om Choubey"));
        Assert.False(SessionResolver.RequestsContinueChat("message Om Choubey hello"));

        var s1 = new SessionState
        {
            SessionId = "s1",
            Pending = new PendingPrompt
            {
                Status = "NeedsConfirmation",
                OriginalGoal = "open WhatsApp and continue chatting with Om Choubey",
                WantsContinueChat = true,
                ActiveContact = "Om Choubey",
                ActiveApp = "WhatsApp"
            }
        };
        var r1 = new NovaAgentRequest { Goal = "yes", SessionId = "s1" };
        SessionResolver.ApplyFollowUp(s1, r1);

        Assert.True(r1.Confirm);
        Assert.NotNull(s1.ContinueChat);
        Assert.Equal("Om Choubey", s1.ContinueChat!.ContactName);
        Assert.True(s1.ContinueChat.IsActiveAt(DateTime.UtcNow));

        // Case 2: Normal prompt, but user explicitly replied "yes, continue chatting".
        var s2 = new SessionState
        {
            SessionId = "s2",
            Pending = new PendingPrompt
            {
                Status = "NeedsConfirmation",
                OriginalGoal = "message Om Choubey hey",
                WantsContinueChat = false,
                ActiveContact = "Om Choubey",
                ActiveApp = "WhatsApp"
            }
        };
        var r2 = new NovaAgentRequest { Goal = "Yes, continue chatting!", SessionId = "s2" };
        SessionResolver.ApplyFollowUp(s2, r2);

        Assert.True(r2.Confirm);
        Assert.NotNull(s2.ContinueChat);
        Assert.Equal("Om Choubey", s2.ContinueChat!.ContactName);

        // Case 3: Negative reply clears both pending and continue-chat grant.
        s2.Pending = new PendingPrompt { Status = "NeedsConfirmation", OriginalGoal = "message Mamma hi" };
        var r3 = new NovaAgentRequest { Goal = "cancel", SessionId = "s2" };
        var cancelRes = SessionResolver.ApplyFollowUp(s2, r3);
        Assert.True(cancelRes.Cancelled);
        Assert.Null(s2.ContinueChat);
    }

    [Fact]
    public async Task GenericToolRegistry_ContinueChatAllowsApprovedContactOnlyAndStillBlocksOtherContactsAndDelete()
    {
        var device = new ChatFakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };

        // Session has ContinueChatContact = "Om Choubey" (Confirm=false on follow-up turn).
        var session = new GenericToolSession
        {
            DeviceId = "mac-1",
            Confirm = false,
            ActiveApp = "WhatsApp",
            ExpectedContactName = "Om Choubey",
            OpenedExpectedContact = true,
            ContinueChatContact = "Om Choubey"
        };

        // Load Mac snapshot (elements: [3] Type a message, [4] Send, [5] Delete chat).
        await tools.ExecuteAsync(new ToolCall("i1", "mac_inspect", """{"app":"WhatsApp"}"""), session, CancellationToken.None);

        // 1. Sending to authorized contact "Om Choubey" succeeds WITHOUT asking again!
        var sendOk = await tools.ExecuteAsync(
            new ToolCall("t1", "mac_type", """{"app":"WhatsApp","id":3,"text":"what's up?","press_enter":true}"""),
            session,
            CancellationToken.None);
        Assert.True(sendOk.Ok, sendOk.Output);
        Assert.Null(sendOk.PauseReason);
        Assert.Contains(device.Sent, c => c.Command == "computer.press_key" && c.Args.GetValueOrDefault("key") == "enter");

        // 2. Clicking "Delete chat" is STILL hard-blocked for confirmation even during continue-chat!
        var deleteBlocked = await tools.ExecuteAsync(
            new ToolCall("d1", "mac_click", """{"app":"WhatsApp","id":5}"""),
            session,
            CancellationToken.None);
        Assert.Equal(TerminationReason.NeedsConfirmation, deleteBlocked.PauseReason);

        // 3. Switching to a DIFFERENT contact ("Mamma") MUST still pause for confirmation!
        session.ExpectedContactName = "Mamma";
        session.OpenedExpectedContact = true;
        var otherContactBlocked = await tools.ExecuteAsync(
            new ToolCall("t2", "mac_type", """{"app":"WhatsApp","id":3,"text":"hi mom","press_enter":true}"""),
            session,
            CancellationToken.None);
        Assert.Equal(TerminationReason.NeedsConfirmation, otherContactBlocked.PauseReason);
    }

    [Fact]
    public void SessionResolver_RevokePhraseRecognizedCleanly()
    {
        Assert.True(SessionResolver.RevokesContinueChat("stop chatting"));
        Assert.True(SessionResolver.RevokesContinueChat("stop auto reply"));
        Assert.True(SessionResolver.RevokesContinueChat("ask me before sending"));
        Assert.True(SessionResolver.RevokesContinueChat("revoke send permission"));
        Assert.False(SessionResolver.RevokesContinueChat("message Om Choubey hey"));
    }

    private sealed class QueuedModel : IToolChatModelProvider
    {
        private readonly Queue<ToolChatReply> _replies = new();
        public List<List<ChatTurn>> Captured { get; } = new();
        public void Enqueue(ToolChatReply reply) => _replies.Enqueue(reply);

        public Task<ToolChatReply> ChatWithToolsAsync(
            IReadOnlyList<ChatTurn> messages,
            IReadOnlyList<ToolSpec> tools,
            CancellationToken cancellationToken = default)
        {
            Captured.Add(messages.ToList());
            return Task.FromResult(_replies.Count > 0
                ? _replies.Dequeue()
                : new ToolChatReply("Stopped after 2 minutes with no reply.", Array.Empty<ToolCall>(), "stop"));
        }
    }

    [Fact]
    public async Task GenericNovaAgent_ContinueChatDoesNotStopEarlyAfterFewMessagesAndStopsOnlyOnWaitTimeout()
    {
        var device = new ChatFakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new QueuedModel();

        // Inspect open WhatsApp chat (already open on Om Choubey — no resolve_contact needed!).
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c0", "mac_inspect", """{"app":"WhatsApp"}""") }, "tool_calls"));
        // Send 4 back-and-forth messages (each resets the 2-min idle counter via mac_type press_enter=true).
        for (var i = 1; i <= 4; i++)
        {
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall($"s{i}", "mac_type", $$"""{"app":"WhatsApp","id":3,"text":"reply {{i}}","press_enter":true}""") }, "tool_calls"));
            model.Enqueue(new ToolChatReply("", new[] { new ToolCall($"w{i}", "wait_for_update", """{"seconds":30,"app":"WhatsApp"}""") }, "tool_calls"));
        }
        // Suppose model tries to stop prematurely after message #4 without hitting WAIT_TIMEOUT!
        model.Enqueue(new ToolChatReply("I've sent 4 messages, I'll stay tuned.", Array.Empty<ToolCall>(), "stop"));
        // Agent MUST nudge it to keep waiting until 2-minute WAIT_TIMEOUT is reached (4 x 30s = 120s).
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w5a", "wait_for_update", """{"seconds":30,"app":"WhatsApp"}""") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w5b", "wait_for_update", """{"seconds":30,"app":"WhatsApp"}""") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("w5c", "wait_for_update", """{"seconds":30,"app":"WhatsApp"}""") }, "tool_calls"));
        // Now 120s idle passed -> WAIT_TIMEOUT emitted -> model can cleanly finish!
        model.Enqueue(new ToolChatReply("No reply arrived for 2 minutes, so I stopped waiting.", Array.Empty<ToolCall>(), "stop"));

        var session = new SessionState
        {
            SessionId = "chat-s1",
            ContinueChat = new ActiveChatPermission
            {
                ContactName = "Om Choubey",
                AppName = "WhatsApp",
                GrantedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30)
            }
        };

        var agent = new GenericNovaAgent(model, tools)
        {
            MaxIdleWaitSeconds = 120,
            MaxTotalWaitSeconds = 240 // Must be automatically lifted during continue-chat!
        };

        var res = await agent.RunAsync(
            new NovaAgentRequest { Goal = "keep chatting with Om Choubey", DeviceId = "mac-1", SessionId = "chat-s1" },
            session,
            CancellationToken.None);

        Assert.True(res.Success, res.Message);
        Assert.Contains("2 minutes", res.Message);
        // Verify the agent injected the [CONTINUE-CHAT ACTIVE] nudge instead of quitting early after 4 messages.
        Assert.Contains(model.Captured, prompt => prompt.Any(m => (m.Content ?? string.Empty).Contains("[CONTINUE-CHAT ACTIVE]")));
        // Verify all 4 messages were sent directly using the already-open header match (no re-asking!).
        Assert.Equal(4, device.Sent.Count(c => c.Command == "computer.press_key" && c.Args.GetValueOrDefault("key") == "enter"));
    }

    [Fact]
    public async Task GenericNovaAgent_PromotesPlainTextSendConfirmationToNeedsConfirmation()
    {
        var device = new ChatFakeDevice();
        var tools = new GenericToolRegistry(device) { Delay = (_, _) => Task.CompletedTask };
        var model = new QueuedModel();

        // Model writes draft with press_enter=false and asks "Do you want me to send it?" in plain prose
        // instead of calling ask_user(kind="confirm").
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c0", "mac_inspect", """{"app":"WhatsApp"}""") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("", new[] { new ToolCall("c1", "mac_type", """{"app":"WhatsApp","id":3,"text":"Hey there!","press_enter":false}""") }, "tool_calls"));
        model.Enqueue(new ToolChatReply("I have written the reply: \"Hey there!\" Do you want me to send it?", Array.Empty<ToolCall>(), "stop"));

        var agent = new GenericNovaAgent(model, tools);
        var res = await agent.RunAsync(
            new NovaAgentRequest { Goal = "message Om Choubey hey", DeviceId = "mac-1", Confirm = false },
            session: null,
            CancellationToken.None);

        Assert.Equal(TerminationReason.NeedsConfirmation, res.Status);
    }

    [Fact]
    public void ContactBook_MatchesPhoneticSpellingVariantsWithoutFalseCollisions()
    {
        var contacts = new List<ContactRecord>
        {
            new() { Name = "Praveen Kotharkar Cg" },
            new() { Name = "Sandeep Verma" },
            new() { Name = "Mohit Sharma" },
            new() { Name = "Mom" }
        };

        // Phonetic variants match cleanly:
        var p = FileContactBook.ResolveDeterministic("Pravin Kotharkar", contacts);
        Assert.Equal(ContactResolutionKind.Exact, p.Kind);
        Assert.Equal("Praveen Kotharkar Cg", p.Matched!.Name);

        var s = FileContactBook.ResolveDeterministic("Sandip Verma", contacts);
        Assert.Equal(ContactResolutionKind.Exact, s.Kind);
        Assert.Equal("Sandeep Verma", s.Matched!.Name);

        // Distinct names do NOT falsely collide:
        var rohit = FileContactBook.ResolveDeterministic("Rohit Sharma", contacts);
        Assert.Equal(ContactResolutionKind.NotFound, rohit.Kind);

        var om = FileContactBook.ResolveDeterministic("Om", contacts);
        Assert.Equal(ContactResolutionKind.NotFound, om.Kind);
    }

    [Fact]
    public async Task ResolveContact_WhenNotInSyncedBook_DoesNotPauseAndAllowsInAppSearchAndDraft()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"nova-contacts-unsaved-{Guid.NewGuid():N}.json");
        try
        {
            var book = new FileContactBook(tmpFile);
            await book.SaveContactsAsync(new[] { new ContactRecord { Name = "Om Choubey" } }, "test");

            var device = new ChatFakeDevice();
            var tools = new GenericToolRegistry(device, contacts: book) { Delay = (_, _) => Task.CompletedTask };
            var session = new GenericToolSession { DeviceId = "mac-1", Confirm = false };

            // 1. Person NOT in synced contacts -> resolve_contact succeeds with in-app search guidance (NO hard pause!).
            var r = await tools.ExecuteAsync(
                new ToolCall("rc1", "resolve_contact", """{"query":"Rohan New Guy"}"""),
                session,
                CancellationToken.None);
            Assert.True(r.Ok, r.Output);
            Assert.Null(r.PauseReason);
            Assert.Contains("search for 'Rohan New Guy' directly", r.Output, StringComparison.OrdinalIgnoreCase);

            // Load WhatsApp snapshot ([1] Search, [2] Om Choubey, [3] Type a message, [4] Send).
            await tools.ExecuteAsync(new ToolCall("i1", "mac_inspect", """{"app":"WhatsApp"}"""), session, CancellationToken.None);

            // 2. Trying to type blind into the already-open chat BEFORE searching is STILL hard-blocked!
            var blindBlocked = await tools.ExecuteAsync(
                new ToolCall("t0", "mac_type", """{"app":"WhatsApp","id":3,"text":"Hey Rohan","press_enter":true}"""),
                session,
                CancellationToken.None);
            Assert.False(blindBlocked.Ok);
            Assert.Contains("BLOCKED:", blindBlocked.Output);

            // 3. Searching inside the app's Search bar [1] and clicking the matching result row [2] unlocks drafting!
            var searched = await tools.ExecuteAsync(
                new ToolCall("s1", "mac_type", """{"app":"WhatsApp","id":1,"text":"Rohan New Guy","press_enter":false}"""),
                session,
                CancellationToken.None);
            Assert.True(searched.Ok, searched.Output);
            Assert.True(session.SearchedContactInApp);

            var clicked = await tools.ExecuteAsync(
                new ToolCall("k1", "mac_click", """{"app":"WhatsApp","id":2}"""),
                session,
                CancellationToken.None);
            Assert.True(clicked.Ok, clicked.Output);
            Assert.True(session.OpenedExpectedContact);

            // 4. Drafting into composer [3] now succeeds and pauses cleanly for user send confirmation!
            var draft = await tools.ExecuteAsync(
                new ToolCall("t1", "mac_type", """{"app":"WhatsApp","id":3,"text":"Hey Rohan","press_enter":true}"""),
                session,
                CancellationToken.None);
            Assert.Equal(TerminationReason.NeedsConfirmation, draft.PauseReason);
            Assert.Contains("I have written the message for Rohan New Guy", draft.PausePrompt);
        }
        finally
        {
            try { File.Delete(tmpFile); } catch { }
        }
    }

    [Fact]
    public void SessionResolver_OneTimeConfirmationAcceptsNaturalYesAndCarriesAcrossClarification()
    {
        // 1. Natural affirmative reply ("Yes, call him.") confirms in ONE step and preserves verified contact.
        var s1 = new SessionState
        {
            SessionId = "one-confirm-1",
            Pending = new PendingPrompt
            {
                Status = "NeedsConfirmation",
                OriginalGoal = "Call Piyush CG on WhatsApp, do a video call.",
                ActiveContact = "Piyush Cg",
                ReplyChannel = "voice"
            }
        };
        var req1 = new NovaAgentRequest { Goal = "Yes, call him.", Confirm = false };
        var res1 = SessionResolver.ApplyFollowUp(s1, req1);
        Assert.False(res1.Cancelled);
        Assert.True(req1.Confirm);
        Assert.Contains("Piyush Cg", req1.Goal, StringComparison.OrdinalIgnoreCase);
        Assert.Null(s1.Pending);

        // 1b. When STT misheard the name in OriginalGoal ("Piyush Ji") but ActiveContact was verified ("Piyush Cg"),
        //     confirming preserves the verified contact so no extra disambiguation happens.
        var s1b = new SessionState
        {
            SessionId = "one-confirm-1b",
            Pending = new PendingPrompt
            {
                Status = "NeedsConfirmation",
                OriginalGoal = "Call Piyush Ji on WhatsApp",
                ActiveContact = "Piyush Cg",
                ReplyChannel = "voice"
            }
        };
        var req1b = new NovaAgentRequest { Goal = "haan kar do", Confirm = false };
        SessionResolver.ApplyFollowUp(s1b, req1b);
        Assert.True(req1b.Confirm);
        Assert.Contains("Piyush Cg", req1b.Goal);

        // 2. Affirmative with negation ("Yes, don't call Piyush, call Mom instead") must NOT confirm Piyush!
        var s2 = new SessionState
        {
            SessionId = "one-confirm-2",
            Pending = new PendingPrompt
            {
                Status = "NeedsConfirmation",
                OriginalGoal = "Call Piyush CG on WhatsApp",
                ActiveContact = "Piyush Cg"
            }
        };
        var req2 = new NovaAgentRequest { Goal = "Yes, don't call him, call Mom instead", Confirm = false };
        SessionResolver.ApplyFollowUp(s2, req2);
        Assert.False(req2.Confirm);

        // 3. Once AlreadyConfirmed=true, answering a follow-up NeedsClarification keeps Confirm=true (no 2nd confirmation!).
        var s3 = new SessionState
        {
            SessionId = "one-confirm-3",
            Pending = new PendingPrompt
            {
                Status = "NeedsClarification",
                OriginalGoal = "Call Piyush on WhatsApp",
                AlreadyConfirmed = true,
                Candidates = new List<string> { "Piyush Cg", "Piyush Gupta" }
            }
        };
        var req3 = new NovaAgentRequest { Goal = "1", Confirm = false };
        SessionResolver.ApplyFollowUp(s3, req3);
        Assert.True(req3.Confirm);
        Assert.Contains("Piyush Cg", req3.Goal);

        // 4. Plain-prose "Do you still want me to start the WhatsApp video call..." matches ConfirmationQuestionPattern,
        //    and a natural "yes place the call" right after a confirmation turn also sets Confirm=true.
        Assert.Matches(
            GenericToolRegistry.ConfirmationQuestionPattern,
            "Bless you! Do you still want me to start the WhatsApp video call with Piyush CG?");

        var s4 = new SessionState
        {
            SessionId = "one-confirm-4",
            Turns = new List<SessionTurn>
            {
                new()
                {
                    AtUtc = DateTime.UtcNow.AddSeconds(-20),
                    Goal = "achoo",
                    Status = "Completed",
                    Summary = "Bless you! Do you still want me to start the WhatsApp video call with Piyush CG?"
                }
            }
        };
        var req4 = new NovaAgentRequest { Goal = "yes place the call to Piyush", Confirm = false };
        SessionResolver.ApplyFollowUp(s4, req4);
        Assert.True(req4.Confirm);
    }
}
