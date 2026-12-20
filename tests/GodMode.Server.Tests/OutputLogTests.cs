using System.Text;
using System.Text.Json;
using GodMode.Server.Models;
using GodMode.Shared.Hubs;
using GodMode.Shared.Models;
using Xunit.Abstractions;
using GodMode.Server.Services;

namespace GodMode.Server.Tests;

/// <summary>
/// Offsets in output.jsonl are bytes, and every offset the server hands out is a line boundary it
/// can resume from, whatever the file's line endings or content.
/// </summary>
public sealed class OutputLogTests : IDisposable
{
    private readonly string _statePath = ServerProcess.CreateWorkDir("outputlog");
    private readonly ITestOutputHelper _output;

    public OutputLogTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose() => ServerProcess.DeleteWorkDir(_statePath);

    private string FilePath => OutputLog.PathOf(_statePath);

    private void WriteFile(string text) => File.WriteAllBytes(FilePath, Encoding.UTF8.GetBytes(text));

    private static long Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    private async Task<(long Offset, string Json)[]> ReadAllAsync(long from)
    {
        var lines = new List<(long, string)>();
        await foreach (var batch in OutputLog.ReadBatchesAsync(_statePath, from))
            lines.AddRange(batch.Select(l => (l.Offset, l.RawJson)));
        return [.. lines];
    }

    [Fact]
    public async Task Writer_ReturnsTheByteOffsetAfterEachLine_ForNonAscii()
    {
        await using (var writer = OutputLog.OpenWriter(_statePath))
        {
            Assert.Equal(Bytes("{\"a\":\"æø 🚀\"}\n"), await writer.AppendAsync("{\"a\":\"æø 🚀\"}"));
            Assert.Equal(Bytes("{\"a\":\"æø 🚀\"}\n{\"b\":1}\n"), await writer.AppendAsync("{\"b\":1}"));
        }

        Assert.Equal(new[] { (Bytes("{\"a\":\"æø 🚀\"}\n"), "{\"a\":\"æø 🚀\"}"), (Bytes("{\"a\":\"æø 🚀\"}\n{\"b\":1}\n"), "{\"b\":1}") },
            await ReadAllAsync(0));
        Assert.Equal(new FileInfo(FilePath).Length, OutputLog.End(_statePath));
    }

    [Fact]
    public async Task CrLfFile_FromBeforeOffsets_ReadsWithoutTheCr_AndOffsetsAfterTheLf()
    {
        WriteFile("{\"a\":\"é\"}\r\n{\"b\":2}\r\n");

        var lines = await ReadAllAsync(0);

        Assert.Equal(new[] { (Bytes("{\"a\":\"é\"}\r\n"), "{\"a\":\"é\"}"), (Bytes("{\"a\":\"é\"}\r\n{\"b\":2}\r\n"), "{\"b\":2}") }, lines);
        Assert.Equal(lines[0].Offset, await OutputLog.StartAsync(_statePath, lines[0].Offset));
        Assert.Equal(new[] { lines[1] }, await ReadAllAsync(lines[0].Offset));
    }

    [Fact]
    public async Task OffsetInsideALine_SnapsForwardToTheNextLine()
    {
        WriteFile("{\"a\":\"ææææ\"}\n{\"b\":2}\n");
        var boundary = Bytes("{\"a\":\"ææææ\"}\n");

        // Inside a multi-byte character, inside the line, and on the \n itself
        foreach (var inside in new[] { 7L, 3L, boundary - 1 })
            Assert.Equal(boundary, await OutputLog.StartAsync(_statePath, inside));
    }

    [Fact]
    public async Task OffsetPastTheEnd_IsNotFromThisFile_AndStartsAtZero()
    {
        WriteFile("{\"a\":1}\n");

        Assert.Equal(0, await OutputLog.StartAsync(_statePath, 1000));
    }

    [Fact]
    public async Task LineCutShort_IsNotRead_AndTheWriterEndsItBeforeAppending()
    {
        WriteFile("{\"a\":1}\n{\"cut");

        Assert.Equal(Bytes("{\"a\":1}\n"), OutputLog.End(_statePath));
        Assert.Equal(new[] { (Bytes("{\"a\":1}\n"), "{\"a\":1}") }, await ReadAllAsync(0));

        await using (var writer = OutputLog.OpenWriter(_statePath))
            await writer.AppendAsync("{\"b\":2}");

        Assert.Equal(new[] { "{\"a\":1}", "{\"cut", "{\"b\":2}" }, (await ReadAllAsync(0)).Select(l => l.Json));
    }

    [Fact]
    public async Task Replay_IsBatched()
    {
        WriteFile(string.Concat(Enumerable.Range(0, 2500).Select(i => $"{{\"i\":{i}}}\n")));

        var batches = new List<int>();
        await foreach (var batch in OutputLog.ReadBatchesAsync(_statePath, 0))
            batches.Add(batch.Count);

        Assert.Equal(new[] { OutputLog.MaxBatchLines, OutputLog.MaxBatchLines, 500 }, batches);
    }

    // ── Generations ──

    [Fact]
    public async Task Generation_OfAFolderFromBeforeGenerations_IsWrittenOnTheFirstRead_AndKept()
    {
        Assert.False(File.Exists(OutputLog.GenerationPathOf(_statePath)));

        var first = await OutputLog.GenerationAsync(_statePath);

        Assert.Equal(first, File.ReadAllText(OutputLog.GenerationPathOf(_statePath)));
        Assert.Equal(first, await OutputLog.GenerationAsync(_statePath));
    }

    [Fact]
    public async Task Generation_FirstReadsAtOnce_AllAgree()
    {
        // On Windows a read racing the first read's rename used to meet a sharing violation
        for (var round = 0; round < 50; round++)
        {
            File.Delete(OutputLog.GenerationPathOf(_statePath));

            var generations = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => OutputLog.GenerationAsync(_statePath))));

            Assert.Single(generations.Distinct());
            Assert.Equal(generations[0], File.ReadAllText(OutputLog.GenerationPathOf(_statePath)));
            Assert.Equal([OutputLog.GenerationPathOf(_statePath)], Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "output-generation*"));
        }
    }

    [Fact]
    public async Task Generation_OfAProjectWithoutAGodModeFolder_IsOneForNoOutput_AndNothingIsWritten()
    {
        var folderless = Path.Combine(_statePath, "never-made");

        var generation = await OutputLog.GenerationAsync(folderless).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(string.IsNullOrEmpty(generation));
        Assert.False(Directory.Exists(folderless));
    }

    [Fact]
    public async Task StartGeneration_ReplacesTheGeneration()
    {
        var before = await OutputLog.GenerationAsync(_statePath);

        var started = OutputLog.StartGeneration(_statePath);

        Assert.NotEqual(before, started);
        Assert.Equal(started, await OutputLog.GenerationAsync(_statePath));
    }

    // ── The last turns (tail mode) ──

    private const string Result = "{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"done\"}";

    private static string Assistant(string text) =>
        $"{{\"type\":\"assistant\",\"message\":{{\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";

    /// <summary>
    /// Where the last <paramref name="turns"/> turns start, by the definition read forwards through the
    /// whole file: after the Nth-last result line, not counting one that ends the file, else 0.
    /// </summary>
    private static long TailStartByDefinition(byte[] file, long turns)
    {
        var results = new List<long>();
        long lastEnd = 0;
        for (int start = 0, newLine; (newLine = Array.IndexOf(file, (byte)'\n', start)) >= 0; start = newLine + 1)
        {
            lastEnd = newLine + 1;
            var text = Encoding.UTF8.GetString(file, start, newLine - start).TrimEnd('\r');
            if (text.StartsWith("{\"type\":\"result\"")) results.Add(lastEnd);
        }
        var counted = results.Where(end => end != lastEnd).ToArray();
        return counted.Length >= turns ? counted[^(int)turns] : 0;
    }

    public static TheoryData<string, string> TailFiles => new()
    {
        { "ends with a result", string.Concat(Enumerable.Range(0, 4).Select(i => $"{Assistant($"t{i}")}\n{Result}\n")) },
        { "ends inside a turn", $"{Assistant("a")}\n{Result}\n{Assistant("b")}\n{Result}\n{Assistant("c")}\n" },
        { "CRLF", $"{Assistant("a")}\r\n{Result}\r\n{Assistant("b")}\r\n{Result}\r\n{Assistant("c")}\r\n{Result}\r\n" },
        { "a line cut short at the end", $"{Assistant("a")}\n{Result}\n{Assistant("b")}\n{Result}\n{{\"type\":\"res" },
        { "lines longer than a block", $"{Assistant(new string('x', 200_000))}\n{Result}\n{Assistant(new string('é', 70_000))}\n{Result}\n{Assistant("c")}\n{Result}\n" },
        { "a result longer than a block", $"{Assistant("a")}\n{Result[..^1]},\"text\":\"{new string('y', 150_000)}\"}}\n{Assistant("b")}\n{Result}\n{Assistant("c")}\n" },
        { "no result", $"{Assistant("a")}\n{Assistant("b")}\n" },
        { "blank lines", $"\n{Result}\n\n{Assistant("a")}\n\n{Result}\n" },
        { "empty", "" },
    };

    [Theory]
    [MemberData(nameof(TailFiles))]
    public async Task Tail_ReadFromTheEnd_StartsWhereTheDefinitionSays(string file, string text)
    {
        WriteFile(text);
        var bytes = File.ReadAllBytes(FilePath);

        foreach (var turns in new long[] { 1, 2, 3, 5 })
        {
            var expected = TailStartByDefinition(bytes, turns);
            var start = await OutputLog.StartAsync(_statePath, -turns);
            Assert.True(expected == start, $"{file}, the last {turns} turns: start at {start}, not {expected}");
        }
    }

    [Fact]
    public async Task Tail_OfA50MBFile_ReadsLessThan1MB()
    {
        // 50 MB of 10-line turns of about 1 KB lines, the last line a result
        var turn = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 9).Select(i => $"{Assistant(new string('z', 1000))}\n")) + $"{Result}\n");
        var turnCount = 50 * 1024 * 1024 / turn.Length;
        await using (var writer = File.Create(FilePath))
            for (var i = 0; i < turnCount; i++) writer.Write(turn);
        var length = new FileInfo(FilePath).Length;

        await using var stream = new CountingStream(new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1, useAsync: true));
        var start = await OutputLog.StartAsync(stream, -2);

        _output.WriteLine($"tail of the last 2 turns of a {length:N0}-byte output.jsonl: read {stream.BytesRead:N0} bytes");
        Assert.Equal(length - 2 * turn.Length, start);
        Assert.True(stream.BytesRead < 1024 * 1024, $"reading the last 2 turns of a {length:N0}-byte file read {stream.BytesRead:N0} bytes");
    }

    // ── Parts: from the last compaction, and "Show earlier" (#621) ──

    private const string Boundary = "{\"type\":\"system\",\"subtype\":\"compact_boundary\",\"compact_metadata\":{\"trigger\":\"auto\",\"pre_tokens\":367441}}";

    /// <summary>
    /// The file's parts by the definition read forwards through it, first first: each from the start of a compact_boundary line
    /// (or 0) up to the next one, as its non-blank lines.
    /// </summary>
    private static List<(long Start, List<(long Offset, string Json)> Lines)> PartsByDefinition(byte[] file)
    {
        var parts = new List<(long Start, List<(long, string)> Lines)> { (0, []) };
        for (int start = 0, newLine; (newLine = Array.IndexOf(file, (byte)'\n', start)) >= 0; start = newLine + 1)
        {
            var text = Encoding.UTF8.GetString(file, start, newLine - start).TrimEnd('\r');
            if (text.Contains("\"subtype\":\"compact_boundary\"") && start > 0) parts.Add((start, []));
            if (text.Trim().Length > 0) parts[^1].Lines.Add((newLine + 1, text));
        }
        return parts;
    }

    public static TheoryData<string, string> PartFiles => new()
    {
        { "no compaction", $"{Init}\n{Assistant("a")}\n{Result}\n{Assistant("b")}\n{Result}\n" },
        { "a compaction as the last line", $"{Init}\n{Assistant("a")}\n{Result}\n{Boundary}\n" },
        { "a compaction as the first line", $"{Boundary}\n{Assistant("a")}\n{Result}\n" },
        { "several compactions", $"{Init}\n{Assistant("a")}\n{Result}\n{Boundary}\n{Assistant("b")}\n{Result}\n{Boundary}\n{Assistant("c")}\n{Result}\n{Boundary}\n{Assistant("d")}\n" },
        { "two compactions in a row", $"{Assistant("a")}\n{Boundary}\n{Boundary}\n{Assistant("b")}\n" },
        { "CRLF and blank lines", $"{Assistant("a")}\r\n\r\n{Boundary}\r\n{Assistant("b")}\r\n\r\n{Boundary}\r\n\r\n" },
        { "compact_boundary as text is no compaction", $"{Assistant("a")}\n{Assistant("compact_boundary")}\n{Assistant("b")}\n" },
        { "lines longer than a block and a batch", $"{Assistant(new string('x', 1_200_000))}\n{Boundary}\n{Assistant(new string('é', 70_000))}\n{Assistant(new string('y', 1_100_000))}\n{Result}\n" },
        { "a part of more lines than a batch", string.Concat(Enumerable.Range(0, 2500).Select(i => $"{Assistant($"a{i}")}\n")) + $"{Boundary}\n{Assistant("b")}\n" },
        { "empty", "" },
    };

    [Theory]
    [MemberData(nameof(PartFiles))]
    public async Task FromLastCompaction_StartsAtTheLastPart_AndEarlierReadsEachPartBefore_InOrder_ToTheStart(string file, string text)
    {
        WriteFile(text);
        var parts = PartsByDefinition(File.ReadAllBytes(FilePath));

        var start = await OutputLog.StartAsync(_statePath, IProjectHub.FromLastCompaction);
        Assert.True(parts[^1].Start == start, $"{file}: the replay starts at {start}, not {parts[^1].Start}");
        Assert.Equal(parts[^1].Lines, await ReadAllAsync(start));

        // Each "Show earlier", back from where the lines held start: a part, in reads that end where the one before began
        for (var part = parts.Count - 2; part >= 0; part--)
        {
            var lines = new List<(long, string)>();
            var reads = 0;
            for (var partStart = false; !partStart; reads++)
            {
                (var from, partStart, var read) = await OutputLog.EarlierAsync(_statePath, start);
                Assert.True(from < start, $"{file}: a read before {start} went on from {from}");
                if (read.Count > 0) Assert.True(read[^1].Offset <= start && read[0].Offset > from, $"{file}: a read before {start} from {from} has lines outside it");
                lines.InsertRange(0, read.Select(l => (l.Offset, l.RawJson)));
                start = from;
            }
            Assert.True(parts[part].Start == start, $"{file}: part {part} starts at {start}, not {parts[part].Start}");
            Assert.Equal(parts[part].Lines, lines);
            _output.WriteLine($"{file}: part {part}, {lines.Count} lines in {reads} reads");
        }
        Assert.Equal(0, start);
        Assert.Equal((0, true, 0), await EarlierAsync(0));
    }

    private async Task<(long From, bool PartStart, int Lines)> EarlierAsync(long before)
    {
        var (from, partStart, lines) = await OutputLog.EarlierAsync(_statePath, before);
        return (from, partStart, lines.Count);
    }

    [Fact]
    public async Task Earlier_FromInsideALine_IsRefused_AndFromPastTheEnd_ReadsNothing()
    {
        WriteFile($"{Assistant("a")}\n{Boundary}\n{Assistant("b")}\n");

        await Assert.ThrowsAsync<ArgumentException>(() => OutputLog.EarlierAsync(_statePath, 3));
        Assert.Equal((1000, true, 0), await EarlierAsync(1000));
    }

    [Fact]
    public async Task FromLastCompaction_OfA25MBFile_ReadsOnlyTheLastPart()
    {
        // As the measured overseer's: 24 MB before its last compaction, a part of 1 MB after it
        var block = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 9).Select(_ => $"{Assistant(new string('z', 10_000))}\n")) + $"{Result}\n");
        await using (var writer = File.Create(FilePath))
        {
            for (var i = 0; i < 24 * 1024 * 1024 / block.Length; i++) writer.Write(block);
            writer.Write(Encoding.UTF8.GetBytes($"{Boundary}\n"));
            for (var i = 0; i < 1024 * 1024 / block.Length; i++) writer.Write(block);
        }
        var length = new FileInfo(FilePath).Length;
        var expected = PartsByDefinition(File.ReadAllBytes(FilePath))[^1].Start;

        await using var stream = new CountingStream(new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1, useAsync: true));
        var start = await OutputLog.StartAsync(stream, IProjectHub.FromLastCompaction);

        _output.WriteLine($"the last compaction of a {length:N0}-byte output.jsonl: at {start:N0}, read {stream.BytesRead:N0} bytes");
        Assert.Equal(expected, start);
        Assert.True(stream.BytesRead < 2 * (length - start), $"finding the last compaction read {stream.BytesRead:N0} bytes");
    }

    // ── Last replies (the fleet's read, voice's last answer) ──

    private static string User(string text) => JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new[] { new { type = "text", text } } } });

    private static string Assistant(params string[] texts) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { role = "assistant", content = texts.Select(text => new { type = "text", text }) } });

    private static string ToolUse() =>
        """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"ls"}}]}}""";

    private static string ResultLine(string result, bool isError = false) => JsonSerializer.Serialize(new { type = "result", is_error = isError, result });

    private const string Init = """{"type":"system","subtype":"init","session_id":"s"}""";

    private void WriteLines(params string[] lines) => WriteFile(string.Concat(lines.Select(line => line + "\n")));

    [Fact]
    public async Task LastReplies_AreEachTurnsLastText_OldestFirst()
    {
        WriteLines(Init, User("one"), Assistant("Looking."), ToolUse(), Assistant("First", "answer"), ResultLine("First\n\nanswer"),
            User("two"), Assistant("Second answer"), ResultLine("Second answer"),
            User("three"), Assistant("Third answer"), ResultLine("Third answer"));

        Assert.Equal([new("Second answer", true), new("Third answer", true)], await OutputLog.LastRepliesAsync(_statePath, 2));
        Assert.Equal(new AssistantReply("First\n\nanswer", true), (await OutputLog.LastRepliesAsync(_statePath, 10))[0]);
        Assert.Equal(3, (await OutputLog.LastRepliesAsync(_statePath, 10)).Count);
    }

    [Fact]
    public async Task LastReplies_TheTurnUnderWay_IsTheLast_OnceItHasText()
    {
        WriteLines(Init, User("one"), Assistant("Done"), ResultLine("Done"), User("two"), Assistant("Working on it"), ToolUse());

        Assert.Equal([new("Done", true), new("Working on it", false)], await OutputLog.LastRepliesAsync(_statePath, 2));
    }

    /// <summary>A resume's init, a message just sent, or a turn of tool calls alone has said nothing yet: the last reply is still the last.</summary>
    [Fact]
    public async Task LastReplies_AfterTheLastResult_LinesWithNoText_AreNoTurn()
    {
        WriteLines(Init, User("one"), Assistant("Done"), ResultLine("Done"), Init, User("two"), ToolUse(), "not json", "");

        Assert.Equal([new("Done", true)], await OutputLog.LastRepliesAsync(_statePath, 1));
    }

    [Fact]
    public async Task LastReplies_ATurnWithNoText_HasItsResultsText_AndAnErrorSaysSo()
    {
        WriteLines(User("one"), ToolUse(), ResultLine("Only the result"), User("two"), ResultLine("It failed", isError: true));

        Assert.Equal([new("Only the result", true), new("It failed", true, IsError: true)], await OutputLog.LastRepliesAsync(_statePath, 2));
    }

    /// <summary>A subagent's messages carry its Task call's id: they are its, not the session's reply.</summary>
    [Fact]
    public async Task LastReplies_SkipASubagentsMessages()
    {
        var subagent = JsonSerializer.Serialize(new
        {
            type = "assistant", parent_tool_use_id = "toolu_task",
            message = new { role = "assistant", content = new[] { new { type = "text", text = "The subagent's report" } } },
        });
        WriteLines(User("one"), Assistant("Asking a subagent."), subagent, ResultLine(""), User("two"), Assistant("Still working"), subagent);

        Assert.Equal([new("Asking a subagent.", true), new("Still working", false)], await OutputLog.LastRepliesAsync(_statePath, 2));
    }

    [Fact]
    public async Task LastReplies_OfNoOutput_AreNone()
    {
        Assert.Empty(await OutputLog.LastRepliesAsync(_statePath, 1));
        WriteLines(Init, User("one"));
        Assert.Empty(await OutputLog.LastRepliesAsync(_statePath, 3));
    }

    [Fact]
    public async Task LastReplies_ReadOnlyAsFarBackAsTheTurnsGo()
    {
        var turn = User("q") + "\n" + Assistant(new string('x', 10_000)) + "\n" + ResultLine("r") + "\n";
        WriteFile(string.Concat(Enumerable.Repeat(turn, 500)) + User("q") + "\n" + Assistant("Last") + "\n" + ResultLine("Last") + "\n");
        var length = new FileInfo(FilePath).Length;

        await using var stream = new CountingStream(File.OpenRead(FilePath));
        Assert.Equal([new("Last", true)], await OutputLog.LastRepliesAsync(stream, 1));
        Assert.True(stream.BytesRead < 1024 * 1024, $"reading the last reply of a {length:N0}-byte file read {stream.BytesRead:N0} bytes");
    }

    /// <summary>A read-only stream over another that counts the bytes read through it.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        private int Count(int read) { BytesRead += read; return read; }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Count(await inner.ReadAsync(buffer.AsMemory(offset, count), ct));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await inner.ReadAsync(buffer, ct));

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); await base.DisposeAsync(); }
    }
}
