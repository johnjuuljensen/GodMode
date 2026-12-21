using GodMode.Server.Services;
using GodMode.Shared.Models;

namespace GodMode.Server.Models;

/// <summary>
/// Internal project information tracked by the server.
/// Composes a <see cref="ProjectStatus"/> for all client-visible state,
/// and adds server-internal fields (process management, subscriptions).
/// </summary>
public class ProjectInfo
{
    public required ProjectStatus Status { get; set; }

    /// <summary>
    /// The working folder: Claude's working directory, where the session's state is too (<see cref="StatePath"/>).
    /// May be updated after create scripts run (scripts can override via result file).
    /// </summary>
    public required string ProjectPath { get; set; }

    /// <summary>
    /// The folder (full path) of the root the session is in, as it was when the session was created or
    /// recovered. Its config and scripts are read there, whatever the root is called now: a root name
    /// that comes to name another folder (a new explicit root that wins the clash) is not this root.
    /// </summary>
    public required string RootPath { get; init; }

    /// <summary>
    /// The session's id, <c>yymmdd-{kind}-{slug}-{suffix}</c> (<see cref="ProjectFiles.SessionState"/>): the
    /// last part of its opaque ID, and the name of its state folder. Unique within its root.
    /// </summary>
    public required string SessionId { get; set; }

    /// <summary>The session's state folder, <c>{ProjectPath}/.godmode/sessions/{SessionId}/</c>: status.json, output.jsonl and the rest.</summary>
    public string StatePath => ProjectFiles.SessionState.PathOf(ProjectPath, SessionId);

    /// <summary>
    /// Whether the session has a conversation: claude was sent a message (each is logged to its
    /// input.jsonl as it is sent) or wrote output of its own (which it does only once it has read its
    /// first input; a session from before input.jsonl was kept has output alone). The stderr of a
    /// claude that failed at its start is logged to output.jsonl too, as <c>error</c> lines, and is no
    /// conversation. A session created with no prompt has none until the user writes its first
    /// message, and claude has nothing to resume for it until then.
    /// </summary>
    public bool HasConversation =>
        new FileInfo(Path.Combine(StatePath, ProjectFiles.SessionState.InputFileName)) is { Exists: true, Length: > 0 }
        || File.Exists(Path.Combine(StatePath, ProjectFiles.SessionState.OutputFileName))
            && ReadShared(Path.Combine(StatePath, ProjectFiles.SessionState.OutputFileName))
                .Any(line => !string.IsNullOrWhiteSpace(line) && ProjectLifecycle.ExtractEventType(line) != ClaudeProcessManager.StderrEventType);

    /// <summary>The lines of a log another writer may hold open.</summary>
    private static IEnumerable<string> ReadShared(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>
    /// Whether the session shares its working folder with others (its action's <c>sharedFolder</c>,
    /// kept in its settings.json): its delete removes only <see cref="StatePath"/>, never the folder.
    /// </summary>
    public bool SharedFolder { get; set; }

    /// <summary>
    /// Whether this session's create made its shared working folder, which did not exist before: the
    /// delete of a create that failed before the session had its state removes that folder too, when
    /// no other session has joined it. In memory only, as such a create is (it has no status.json).
    /// </summary>
    public bool MadeSharedFolder { get; set; }

    /// <summary>
    /// claude's session GUID (<c>--session-id</c>, <c>--resume</c>), kept in <c>session-id</c> in the state folder.
    /// Not the session's id: GodMode replaces it when a resume finds no conversation.
    /// </summary>
    public string? ClaudeSessionId { get; set; }

    /// <summary>
    /// The name of the create action used to create this project.
    /// Used to look up action-specific config for teardown and resume.
    /// </summary>
    public string? ActionName { get; set; }

    /// <summary>
    /// The profile this project belongs to.
    /// Set at creation time and during recovery.
    /// </summary>
    public string? ProfileName { get; set; }

    /// <summary>
    /// The <c>CLAUDE_CONFIG_DIR</c> its last launch ran claude under, full path; null before its first launch on this
    /// server. Sessions in one config dir reach each other through Claude Code's own channel; a parent in another
    /// gets the server's notices instead.
    /// </summary>
    public string? ConfigDir { get; set; }

    /// <summary>
    /// Who was logged in to <see cref="ConfigDir"/> when its last launch ran claude (issue #623): what claude said of its
    /// rate limit since is of that login's account. Null when nobody was, or before its first launch on this server.
    /// </summary>
    public Services.AccountLogin? Login { get; set; }

    /// <summary>
    /// The user stopped it, and has not resumed it or sent it anything since (issue #623): their resume or next send goes
    /// through even while its account counts as rate-limited (and so above any ceiling), as "Send anyway" does. Cleared
    /// by that resume or send, and by claude's next refusal. In memory: a restart forgets it.
    /// </summary>
    public bool StoppedByUser { get; set; }

    /// <summary>
    /// Whether its action ends turns quietly (<see cref="Shared.Models.CreateAction.QuietTurns"/>), as its root's config
    /// said at its last launch; false before its first launch on this server.
    /// </summary>
    public bool QuietTurns { get; set; }

    /// <summary>
    /// When its root's status script last reported on it, whatever it reported; null before the first such report on
    /// this server. <see cref="PullRequestStatus.ChangedAt"/> is when the pull request's state was first seen, not last read.
    /// </summary>
    public DateTime? PullRequestReadAt { get; set; }

    /// <summary>
    /// The token the project's claude calls GodMode's MCP endpoint with. Issued afresh for every
    /// launch, handed to claude only in its MCP config file, and cleared when that launch's process exits.
    /// </summary>
    public string? ProjectToken { get => Volatile.Read(ref ProjectTokenField); set => Volatile.Write(ref ProjectTokenField, value); }

    /// <summary><see cref="ProjectToken"/>'s field, for a launch's exit to clear only its own token (<see cref="Interlocked.CompareExchange{T}(ref T, T, T)"/>).</summary>
    internal string? ProjectTokenField;

    /// <summary>The process, its output pipeline and the locks that order changes to <see cref="Status"/>.</summary>
    public ProjectProcess Process { get; } = new();

    public HashSet<string> SubscribedConnections { get; } = new();
}
