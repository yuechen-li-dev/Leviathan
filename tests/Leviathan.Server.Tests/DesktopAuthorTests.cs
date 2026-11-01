using System.Text.Json;
using Leviathan.Server.Platform.Projects;
using Xunit;

namespace Leviathan.Server.Tests;

public sealed class DesktopAuthorTests
{
    private sealed class Channel(bool block = false) : IAuthorAgentChannel
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Calls { get; } = [];
        public Task Event(object value, CancellationToken ct) => Task.CompletedTask;
        public async Task<JsonElement> Invoke(string name, JsonElement arguments, CancellationToken ct) {
            Calls.Add(name); Entered.TrySetResult();
            if (block) await Task.Delay(Timeout.Infinite, ct);
            return JsonSerializer.SerializeToElement(new { ok = true, result = new { accepted = true } });
        }
    }
    [Fact]
    public void Presence_is_owner_bound_and_only_authenticated_native_activity_marks_it_seen()
    {
        var connections = new DesktopAuthorConnections();
        var token = connections.Pair("owner", "claude-code");
        Assert.Null(connections.LastSeen(token, "owner"));
        connections.Resolve(token)!.Seen();
        Assert.NotNull(connections.LastSeen(token, "owner"));
        Assert.Null(connections.LastSeen(token, "other"));
        connections.Revoke(token, "owner");
        Assert.Null(connections.LastSeen(token, "owner"));
    }

    [Fact]
    public async Task Native_context_preserves_the_task_origin_and_host_application_policy()
    {
        var ct = TestContext.Current.CancellationToken;
        var context = JsonSerializer.SerializeToElement(new { task = "", taskSource = "native-chat", project = new { root = "part.firmament" }, application = "review", budget = new { minutes = 20 } });
        var candidate = new DesktopAuthorConnections.Candidate("Keep intent", "[]", HeliosAuthorEndpoints.Tools, new Channel(), ct, context);
        try {
            var response = await candidate.Invoke("task_context", JsonSerializer.SerializeToElement(new { }), ct);
            var result = JsonDocument.Parse(((ModelContextProtocol.Protocol.TextContentBlock)response.Content[0]).Text!).RootElement.GetProperty("result");
            Assert.Equal("native-chat", result.GetProperty("taskSource").GetString());
            Assert.Equal("part.firmament", result.GetProperty("project").GetProperty("root").GetString());
            Assert.Equal("review", result.GetProperty("application").GetString());
            Assert.Equal("Keep intent", result.GetProperty("instructions").GetString());
        } finally { candidate.Close(); }
    }

    [Fact]
    public async Task Cancellation_records_a_terminal_outcome_before_releasing_the_candidate()
    {
        var connections = new DesktopAuthorConnections();
        var token = connections.Pair("owner", "claude-code");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = connections.Run(token, "owner", "claude-code", "", "", HeliosAuthorEndpoints.Tools, new Channel(), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Null(connections.Resolve(token)!.Active);
        Assert.Equal("Cancelled", connections.Resolve(token)!.LastOutcome);
    }

    [Fact]
    public async Task Pairings_are_client_and_owner_bound_reusable_and_revocable()
    {
        var connections = new DesktopAuthorConnections(); var channel = new Channel(); var ct = TestContext.Current.CancellationToken;
        var pairing = connections.Pair("owner", "antigravity");
        Assert.Equal(pairing, connections.Pair("owner", "antigravity", pairing));
        await Assert.ThrowsAsync<LocalAiException>(() => connections.Run(pairing, "other", "antigravity", "", "", HeliosAuthorEndpoints.Tools, channel, ct));
        await Assert.ThrowsAsync<LocalAiException>(() => connections.Run(pairing, "owner", "claude-code", "", "", HeliosAuthorEndpoints.Tools, channel, ct));
        var running = connections.Run(pairing, "owner", "antigravity", "", "", HeliosAuthorEndpoints.Tools, channel, ct);
        Assert.False(connections.Revoke(pairing, "other"));
        await Assert.ThrowsAsync<LocalAiException>(() => connections.Run(pairing, "owner", "antigravity", "", "", HeliosAuthorEndpoints.Tools, channel, ct));
        Assert.True(connections.Revoke(pairing, "owner"));
        await Assert.ThrowsAsync<LocalAiException>(() => running);
        Assert.Null(connections.Resolve(pairing));
    }
    [Fact]
    public async Task Current_candidate_must_build_and_edits_invalidate_finish_admission()
    {
        var channel = new Channel(); var ct = TestContext.Current.CancellationToken; var empty = JsonSerializer.SerializeToElement(new { });
        var candidate = new DesktopAuthorConnections.Candidate("Keep intent", "Task", HeliosAuthorEndpoints.Tools, channel, ct);
        try {
            var finish = JsonSerializer.SerializeToElement(new { summary = "Done" });
            Assert.True((await candidate.Invoke("finish_task", finish, ct)).IsError);
            Assert.False((await candidate.Invoke("build", empty, ct)).IsError);
            await candidate.Invoke("edit_file", empty, ct);
            Assert.True((await candidate.Invoke("finish_task", finish, ct)).IsError);
            await candidate.Invoke("build", empty, ct);
            Assert.False((await candidate.Invoke("finish_task", finish, ct)).IsError);
            Assert.Equal("Done", await candidate.Completion.Task);
            Assert.True((await candidate.Invoke("edit_file", empty, ct)).IsError);
        } finally { candidate.Close(); }
    }
    [Fact]
    public async Task Cancelling_an_inflight_native_tool_aborts_the_candidate_and_releases_waiters()
    {
        var ct = TestContext.Current.CancellationToken;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var channel = new Channel(true);
        var candidate = new DesktopAuthorConnections.Candidate("", "", HeliosAuthorEndpoints.Tools, channel, ct);
        try {
            var pending = candidate.Invoke("build", JsonSerializer.SerializeToElement(new { }), request.Token);
            await channel.Entered.Task.WaitAsync(ct); request.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await Assert.ThrowsAsync<LocalAiException>(() => candidate.Completion.Task);
            Assert.True((await candidate.Invoke("build", JsonSerializer.SerializeToElement(new { }), ct)).IsError);
        } finally { candidate.Close(); }
    }
}
