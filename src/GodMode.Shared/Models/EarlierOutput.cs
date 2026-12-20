namespace GodMode.Shared.Models;

/// <summary>
/// A read of a project's output before the lines a client holds, as <see cref="Hubs.IProjectHub.GetEarlierOutput"/> gives it
/// (issue #621). The output is in parts, each from a compaction (its <c>system/compact_boundary</c> line) to the next, the first
/// from the start.
/// </summary>
/// <param name="Generation">The output generation read. Another than the one asked for: the output started over, and nothing was read.</param>
/// <param name="FromOffset">Where <paramref name="Lines"/> start in <c>output.jsonl</c>: the next read goes on before it. 0 is the file's start.</param>
/// <param name="PartStart">Whether <paramref name="FromOffset"/> is where the part starts: its compaction's line, or the file's start.</param>
/// <param name="Lines">The lines from <paramref name="FromOffset"/> up to the offset asked for, oldest first.</param>
public sealed record EarlierOutput(string Generation, long FromOffset, bool PartStart, OutputLine[] Lines);
