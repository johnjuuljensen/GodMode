using GodMode.FakeClaude;
using GodMode.Server.Services;
using GodMode.Shared.Enums;
using GodMode.Shared.Hubs;
using GodMode.Shared.Models;

namespace GodMode.Server.Tests.Lifecycle;

/// <summary>
/// A client that comes back gets only what it has not seen: it resubscribes from the offset it
/// reached, the server replays from there in batches, and live output carries on after the replay
/// with nothing lost or repeated.
/// </summary>
public class OutputResumeTests
{
    private const int K = 20;
    private const int M = 40;

    /// <summary>Non-ASCII on purpose: offsets are bytes of UTF-8, not characters.</summary>
    private static string Text(string prefix, int i) => $"{prefix}{i} æøå — ✓ 🚀";

    /// <summary>An assistant line with <paramref name="text"/> unescaped, as the real CLI writes non-ASCII.</summary>
    private static string Assistant(string text) =>
        $$$$$"""{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"{{{{{text}}}}}"}]}}""";

    [Fact]
    public async Task Resubscribe_FromTheLastOffset_ReceivesEveryLineOnce_InOrder()
    {
        var script = new FakeScript().EmitInit().AwaitStdin();
        for (var i = 0; i < K; i++) script.Emit(Assistant(Text("a", i)));
        script.AwaitStdin();
        // Slow enough that the second subscription's replay overlaps lines still being written
        for (var i = 0; i < M; i++) script.Sleep(5).Emit(Assistant(Text("b", i)));
        script.EmitResult().AwaitStdin();
        await using var harness = new LifecycleHarness(script);
        var created = await harness.CreateProjectAsync();

        var first = harness.Connect("c1");
        await first.SubscribeAsync(created.Id, 0);
        await WaitForLineAsync(harness, first, created.Id, Text("a", K - 1));
        var offset = LastOffset(first, created.Id);
        var generation = Generation(first, created.Id);
        await first.DisconnectAsync();

        await harness.Projects.SendInputAsync(created.Id, "more");
        await LifecycleHarness.WaitUntilAsync(() => Task.FromResult(harness.ReadOutputFile(created.Id).Contains(Text("b", 0))), null,
            () => $"the second turn did not start.\n{harness.Describe(created.Id)}");
        var second = harness.Connect("c2");
        await second.SubscribeAsync(created.Id, offset, "s2", generation);
        await harness.WaitForStateAsync(created.Id, ProjectState.Idle);
        await WaitForLineAsync(harness, second, created.Id, "\"type\":\"result\"");

        var received = Lines(first, created.Id).Concat(Lines(second, created.Id)).ToArray();
        var written = FileLines(harness, created.Id);
        var duplicates = received.GroupBy(l => l).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
        var gaps = written.Except(received).ToArray();
        Assert.True(duplicates.Length == 0 && gaps.Length == 0,
            $"resubscribing from offset {offset}: {duplicates.Length} lines received twice, {gaps.Length} never received " +
            $"({received.Length} received, {written.Length} written).\n{harness.Describe(created.Id)}");
        Assert.Equal(written, received);
    }

    [Fact]
    public async Task Replay_OfA5000LineTranscript_IsFewerThan50HubMessages()
    {
        const int lines = 5000;
        var script = new FakeScript().EmitInit();
        for (var i = 0; i < lines - 2; i++) script.Emit(Assistant(Text("line", i)));
        script.EmitResult().AwaitStdin();
        await using var harness = new LifecycleHarness(script);
        var created = await harness.CreateProjectAsync();
        await harness.WaitForStateAsync(created.Id, ProjectState.Idle);
        await LifecycleHarness.WaitUntilAsync(() => Task.FromResult(FileLines(harness, created.Id).Length == lines), null,
            () => $"output.jsonl does not have {lines} lines.\n{harness.Describe(created.Id)}");

        var connection = harness.Connect("c1");
        await connection.SubscribeAsync(created.Id, 0);

        var messages = connection.Received.Count(p => p.ProjectId == created.Id && p.Method != nameof(IProjectHubClient.StatusChanged));
        Assert.Equal(FileLines(harness, created.Id), Lines(connection, created.Id));
        Assert.True(messages < 50, $"replaying {lines} lines took {messages} hub messages");
    }

    [Fact]
    public async Task EveryLine_CarriesTheByteOffsetAfterIt_AndTheStatusKeepsTheLast()
    {
        var script = new FakeScript().EmitInit();
        for (var i = 0; i < K; i++) script.Emit(Assistant(Text("a", i)));
        script.EmitResult().AwaitStdin();
        await using var harness = new LifecycleHarness(script);
        var created = await harness.CreateProjectAsync();
        var connection = harness.Connect("c1");
        await connection.SubscribeAsync(created.Id, 0);
        await harness.WaitForStateAsync(created.Id, ProjectState.Idle);
        await WaitForLineAsync(harness, connection, created.Id, "\"type\":\"result\"");

        var bytes = File.ReadAllBytes(Path.Combine(harness.StatePath(created.Id), "output.jsonl"));
        var ends = bytes.Select((b, i) => (b, i)).Where(x => x.b == (byte)'\n').Select(x => (long)x.i + 1).ToArray();
        Assert.Equal(ends, Received(connection, created.Id).Select(l => l.Offset));
        Assert.Equal(bytes.LongLength, (await harness.Projects.GetStatusAsync(created.Id)).OutputOffset);
    }

    [Fact]
    public async Task Subscribe_ReplaysInBatches_ThenCompletes_BeforeAnyLiveLine()
    {
        var script = new FakeScript().EmitInit().AwaitStdin();
        for (var i = 0; i < K; i++) script.Emit(Assistant(Text("a", i)));
        script.AwaitStdin();
        for (var i = 0; i < M; i++) script.Emit(Assistant(Text("b", i)));
        script.AwaitStdin();
        await using var harness = new LifecycleHarness(script);
        var created = await harness.CreateProjectAsync();
        await LifecycleHarness.WaitUntilAsync(() => Task.FromResult(FileLines(harness, created.Id).Length == K + 1), null,
            () => $"the first lines were not written.\n{harness.Describe(created.Id)}");

        var connection = harness.Connect("c1");
        await connection.SubscribeAsync(created.Id, 0);
        await harness.Projects.SendInputAsync(created.Id, "more");
        await WaitForLineAsync(harness, connection, created.Id, Text("b", M - 1));

        var pushes = connection.Received.Where(p => p.ProjectId == created.Id && p.Method != nameof(IProjectHubClient.StatusChanged)).ToArray();
        var complete = Array.FindIndex(pushes, p => p.Method == nameof(IProjectHubClient.OutputReplayComplete));
        Assert.All(pushes[..complete], p => Assert.Equal(nameof(IProjectHubClient.OutputBatch), p.Method));
        Assert.All(pushes[(complete + 1)..], p => Assert.Equal(nameof(IProjectHubClient.OutputReceived), p.Method));
        Assert.Equal(0, pushes[0].Offset);
        Assert.Equal(pushes[complete - 1].Lines![^1].Offset, pushes[complete].Offset);
        Assert.Equal(FileLines(harness, created.Id), Lines(connection, created.Id));
    }

    [Theory]
    [InlineData(-1, new[] { "three" })]
    [InlineData(-2, new[] { "two", "three" })]
    [InlineData(-5, new[] { "one", "two", "three" })]
    public async Task SubscribeFromMinusN_ReplaysTheLastNTurns(long fromOffset, string[] turns)
    {
        await using var harness = new LifecycleHarness(new FakeScript().EmitInit()
            .EmitAssistant("one").EmitResult().EmitAssistant("two").EmitResult().EmitAssistant("three").EmitResult().AwaitStdin());
        var created = await harness.CreateProjectAsync();
        await LifecycleHarness.WaitUntilAsync(() => Task.FromResult(FileLines(harness, created.Id).Length == 7), null,
            () => $"the turns were not written.\n{harness.Describe(created.Id)}");

        var connection = harness.Connect("c1");
        await connection.SubscribeAsync(created.Id, fromOffset);

        var assistant = Lines(connection, created.Id).Where(l => l.Contains("\"assistant\"")).ToArray();
        Assert.Equal(turns.Length, assistant.Length);
        Assert.All(turns.Zip(assistant), t => Assert.Contains($"\"{t.First}\"", t.Second));
        Assert.Contains("\"result\"", Lines(connection, created.Id)[^1]);
        Assert.Equal(turns.Length == 3, Lines(connection, created.Id)[0].Contains("\"init\""));
    }

    [Fact]
    public async Task EveryBatchAndComplete_CarriesItsSubscription_AndTheFilesGeneration()
    {
        var script = new FakeScript().EmitInit();
        for (var i = 0; i < K; i++) script.Emit(Assistant(Text("a", i)));
        script.EmitResult().AwaitStdin();
        await using var harness = new LifecycleHarness(script);
        var created = await harness.CreateProjectAsync();
        await LifecycleHarness.WaitUntilAsync(() => Task.FromResult(FileLines(harness, created.Id).Length == K + 2), null,
            () => $"the lines were not written.\n{harness.Describe(created.Id)}");
        var onDisk = File.ReadAllText(OutputLog.GenerationPathOf(harness.StatePath(created.Id)));

        var connection = harness.Connect("c1");
        await connection.SubscribeAsync(created.Id, 0, "tile-1");
        await connection.SubscribeAsync(created.Id, -1, "tile-2");

        var replays = Replays(connection, created.Id);
        Assert.Equal(["tile-1", "tile-2"], replays.Where(p => p.Method == nameof(IProjectHubClient.OutputReplayComplete)).Select(p => p.SubscriptionId));
        Assert.All(replays, p => Assert.Equal(onDisk, p.Generation));
        var first = replays.TakeWhile(p => p.SubscriptionId == "tile-1").ToArray();
        Assert.Equal(nameof(IProjectHubClient.OutputReplayComplete), first[^1].Method);
        Assert.All(replays.Skip(first.Length), p => Assert.Equal("tile-2", p.SubscriptionId));
    }

    /// <summary>
    /// The godmode-dev retry: a project deleted and created again with the same ID, while a client
    /// holds an offset into the first one's output. The new file is longer than that offset, so only
    /// the generation tells the client's offset is not in it.
    /// </summary>
    [Fact]
    public async Task DeletedAndCreatedAgain_IsAnotherId_AndAResubscribeFromTheOldOffset_ReplaysTheNewFileFromZero_InItsGeneration()
    {
        await using var harness = new LifecycleHarness(new FakeScript().EmitInit().EmitAssistant("first conversation").EmitResult().AwaitStdin());
        var created = await harness.CreateProjectAsync();
        var first = harness.Connect("c1");
        await first.SubscribeAsync(created.Id, 0);
        await WaitForLineAsync(harness, first, created.Id, "\"type\":\"result\"");
        var (oldOffset, oldGeneration) = (LastOffset(first, created.Id), Generation(first, created.Id));
        await first.DisconnectAsync();

        await harness.Projects.DeleteProjectAsync(created.Id, force: true);
        var script = new FakeScript().EmitInit();
        for (var i = 0; i < K; i++) script.Emit(Assistant(Text("second conversation ", i)));
        harness.UseScript(script.EmitResult().AwaitStdin());
        var recreated = await harness.CreateProjectAsync();
        // A new session: the name gives it the same slug, the random suffix another id
        Assert.NotEqual(created.Id, recreated.Id);
        Assert.Equal(Path.GetFileName(harness.ProjectPath(created.Id)), Path.GetFileName(harness.ProjectPath(recreated.Id)));
        await LifecycleHarness.WaitUntilAsync(() => Task.FromResult(FileLines(harness, recreated.Id).Length == K + 2), null,
            () => $"the new conversation was not written.\n{harness.Describe(recreated.Id)}");
        Assert.True(new FileInfo(OutputLog.PathOf(harness.StatePath(recreated.Id))).Length > oldOffset,
            "the new output.jsonl must be longer than the old offset, or its end alone would send the client back to 0");

        var second = harness.Connect("c2");
        await second.SubscribeAsync(recreated.Id, oldOffset, "s2", oldGeneration);

        var replays = Replays(second, recreated.Id);
        var newGeneration = File.ReadAllText(OutputLog.GenerationPathOf(harness.StatePath(recreated.Id)));
        Assert.NotEqual(oldGeneration, newGeneration);
        Assert.Equal(0, replays[0].Offset);
        Assert.All(replays, p => Assert.Equal(newGeneration, p.Generation));
        Assert.Equal(FileLines(harness, recreated.Id), Lines(second, recreated.Id));
        Assert.DoesNotContain(Lines(second, recreated.Id), l => l.Contains("first conversation"));
    }

    /// <summary>
    /// A create that failed before its script made the folder (godmode-dev's) leaves an Error project
    /// with no .godmode, so no output. Subscribing replays nothing and completes, from 0 or from an
    /// offset held, and writes nothing where the project has no folder.
    /// </summary>
    [Fact]
    public async Task ProjectWithoutAGodModeFolder_ReplaysNothing_AndCompletes_WritingNothing()
    {
        await using var harness = new LifecycleHarness(new FakeScript().EmitInit().AwaitStdin(),
            rootConfig: new Dictionary<string, object> { ["scriptsCreateFolder"] = true, ["create"] = "make.ps1" });
        File.WriteAllText(Path.Combine(harness.RootPath, ".godmode-root", "make.ps1"), "exit 1");
        await Assert.ThrowsAnyAsync<Exception>(() => harness.CreateProjectAsync());
        var projectId = Assert.Single(await harness.Projects.ListProjectsAsync()).Id;
        Assert.Matches(LifecycleHarness.IdPattern("p1"), projectId);
        Assert.Equal(ProjectState.Error, (await harness.Projects.GetStatusAsync(projectId)).State);

        var connection = harness.Connect("c1");
        await connection.SubscribeAsync(projectId, 0, "s1").WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SubscribeAsync(projectId, 40, "s2", "a-generation-it-never-had").WaitAsync(TimeSpan.FromSeconds(5));

        var replays = Replays(connection, projectId);
        Assert.Equal([(nameof(IProjectHubClient.OutputReplayComplete), "s1", 0L), (nameof(IProjectHubClient.OutputReplayComplete), "s2", 0L)],
            replays.Select(p => (p.Method, p.SubscriptionId, p.Offset!.Value)));
        Assert.All(replays, p => Assert.False(string.IsNullOrEmpty(p.Generation)));
        Assert.False(Directory.Exists(harness.ProjectPath(projectId)), "subscribing made a folder the project does not have");
    }

    // ── From the last compaction, and "Show earlier" (#621) ──

    private const string Boundary = """{"type":"system","subtype":"compact_boundary","compact_metadata":{"trigger":"manual","pre_tokens":1000}}""";

    [Fact]
    public async Task Subscribe_FromLastCompaction_ReplaysTheLastPart_ThenLive_AndEarlierReadsEachPartBefore()
    {
        var script = new FakeScript().EmitInit().AwaitStdin().Emit(Assistant(Text("a", 0))).EmitResult()
            .Emit(Boundary).Emit(Assistant(Text("b", 0))).EmitResult()
            .Emit(Boundary).Emit(Assistant(Text("c", 0))).EmitResult().AwaitStdin()
            .Emit(Boundary).Emit(Assistant(Text("d", 0))).EmitResult().AwaitStdin();
        await using var harness = new LifecycleHarness(script);
        var created = await harness.CreateProjectAsync();
        await harness.WaitForStateAsync(created.Id, ProjectState.Idle);
        await LifecycleHarness.WaitUntilAsync(() => Task.FromResult(FileLines(harness, created.Id).Count(l => l.Contains("\"type\":\"result\"")) == 3), null,
            () => $"output.jsonl does not have its first 3 turns.\n{harness.Describe(created.Id)}");
        var written = FileLines(harness, created.Id);
        var last = Array.LastIndexOf(written, Boundary);
        var before = Array.LastIndexOf(written, Boundary, last - 1);

        var connection = harness.Connect("c1");
        await connection.SubscribeAsync(created.Id, IProjectHub.FromLastCompaction);
        var replays = Replays(connection, created.Id);
        var start = replays[0].Offset!.Value;
        var generation = Generation(connection, created.Id);
        Assert.Equal(written[last..], Lines(connection, created.Id));

        // A compaction while it is followed comes live, as any line
        await harness.Projects.SendInputAsync(created.Id, "more");
        await WaitForLineAsync(harness, connection, created.Id, Text("d", 0));
        var live = Lines(connection, created.Id)[(written.Length - last)..];
        Assert.True(Array.IndexOf(live, Boundary) is >= 0 and var at && at < Array.IndexOf(live, Assistant(Text("d", 0))), string.Join("\n", live));

        // Each "Show earlier" reads the part before, from its compaction, to the start
        var earlier = new List<string[]>();
        while (start > 0)
        {
            var read = await connection.GetEarlierOutputAsync(created.Id, generation, start);
            Assert.Equal(generation, read.Generation);
            Assert.True(read.PartStart);
            earlier.Add(read.Lines.Select(l => l.RawJson).ToArray());
            Assert.Equal(start, read.Lines[^1].Offset);
            start = read.FromOffset;
        }
        Assert.Equal([written[before..last], written[..before]], earlier);

        // In another generation, nothing is read: the output it names started over
        var elsewhere = await connection.GetEarlierOutputAsync(created.Id, "another", replays[0].Offset!.Value);
        Assert.Equal((generation, true, 0), (elsewhere.Generation, elsewhere.PartStart, elsewhere.Lines.Length));
    }

    // ── What a client sees ──

    /// <summary>The replay pushes (batches and completes) the connection received for the project, in order.</summary>
    private static HubPush[] Replays(HarnessConnection connection, string projectId) =>
        connection.Received.Where(p => p.ProjectId == projectId
            && p.Method is nameof(IProjectHubClient.OutputBatch) or nameof(IProjectHubClient.OutputReplayComplete)).ToArray();

    /// <summary>The generation the connection's last replay was in: what it resubscribes with.</summary>
    private static string Generation(HarnessConnection connection, string projectId) => Replays(connection, projectId)[^1].Generation!;

    /// <summary>The output lines the connection received for the project, replayed and live, in order.</summary>
    private static OutputLine[] Received(HarnessConnection connection, string projectId) =>
        connection.Received.Where(p => p.ProjectId == projectId)
            .SelectMany(p => p.Method switch
            {
                nameof(IProjectHubClient.OutputBatch) => p.Lines!,
                nameof(IProjectHubClient.OutputReceived) => [new OutputLine(p.Offset!.Value, p.RawJson!)],
                _ => [],
            }).ToArray();

    private static string[] Lines(HarnessConnection connection, string projectId) =>
        Received(connection, projectId).Select(l => l.RawJson).ToArray();

    /// <summary>The offset a client resubscribes from: its last line's.</summary>
    private static long LastOffset(HarnessConnection connection, string projectId) => Received(connection, projectId)[^1].Offset;

    private static Task WaitForLineAsync(LifecycleHarness harness, HarnessConnection connection, string projectId, string text) =>
        LifecycleHarness.WaitUntilAsync(() => Task.FromResult(Lines(connection, projectId).Any(l => l.Contains(text))), null,
            () => $"{connection.ConnectionId} did not receive a line with {text}; it has {Lines(connection, projectId).Length}.\n{harness.Describe(projectId)}");

    private static string[] FileLines(LifecycleHarness harness, string projectId) =>
        harness.ReadOutputFile(projectId).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
}