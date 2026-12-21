using GodMode.Server.Models;
using GodMode.Shared.Enums;
using GodMode.Shared.Models;

namespace GodMode.Server.Services;

/// <summary>
/// Interface for managing projects and their lifecycle.
/// </summary>
public interface IProjectManager
{
    /// <summary>
    /// Lists all server-defined profiles.
    /// </summary>
    Task<ProfileInfo[]> ListProfilesAsync();

    /// <summary>
    /// Lists all available project roots with their input schemas.
    /// </summary>
    Task<ProjectRootInfo[]> ListProjectRootsAsync();

    /// <summary>The usage of every account the server's sessions have reported on (issue #600): the hub's <c>GetUsage</c>.</summary>
    AccountUsage[] GetUsage();

    /// <summary>
    /// Lists all projects across all project roots.
    /// </summary>
    Task<ProjectSummary[]> ListProjectsAsync();

    /// <summary>
    /// Gets the status of a specific project.
    /// </summary>
    Task<ProjectStatus> GetStatusAsync(string projectId);

    /// <summary>
    /// Creates a new project using the config-driven workflow, or, for an action that starts no
    /// session, runs its scripts and tracks nothing (<see cref="CreateProjectResult.Project"/> null).
    /// </summary>
    Task<CreateProjectResult> CreateProjectAsync(CreateProjectRequest request);

    /// <summary>
    /// Sends input to a running project.
    /// </summary>
    Task SendInputAsync(string projectId, string input);

    /// <summary>
    /// Answers the project whether its claude runs or not (hub ReplyAndResume): input to a running
    /// one, else a resume, the input, and a wait for claude to report its session started. Without
    /// <paramref name="answersPending"/> (the fleet's <c>send</c>), a pending permission prompt or
    /// question refuses it (<see cref="InvalidOperationException"/>), changing nothing: those are the user's.
    /// <paramref name="spoken"/> (hub ReplyByVoice): the text was transcribed from speech, and reaches claude marked so
    /// (<see cref="SpokenInput.Mark"/>).
    /// </summary>
    Task ReplyAndResumeAsync(string projectId, string text, bool answersPending = true, bool spoken = false);

    /// <summary>
    /// Asks the project for its recap (hub AskForRecap, issue #513): sends <c>/recap</c> to a project with no recap whose claude
    /// can take input now, once for as long as the server tracks it. No turn of the user's, and no seeing of its last result.
    /// </summary>
    Task<RecapAsk> AskForRecapAsync(string projectId);

    /// <summary>
    /// The MCP <c>message_parent</c> tool: holds <paramref name="text"/> for the project's parent, labelled with the
    /// project, and delivers it if the parent can take input now. Refused (<see cref="InvalidOperationException"/>)
    /// when the project has no parent or its parent is gone, and (<see cref="ArgumentException"/>) for an empty text
    /// or one over <see cref="SessionInbox.MaxTextLength"/>.
    /// </summary>
    Task<Delivery> MessageParentAsync(string projectId, string text);

    /// <summary>
    /// The MCP <c>compact</c> tool (issue #579): schedules <c>/compact <paramref name="instructions"/></c> for when the
    /// project's turn ends, then <paramref name="continuation"/> as its next input. Refused
    /// (<see cref="InvalidOperationException"/>) outside a turn, while one is pending, and while the session is in a
    /// <c>/compact</c> it did not ask for; (<see cref="ArgumentException"/>) for an empty continuation, or a text over
    /// <see cref="SessionInbox.MaxTextLength"/>.
    /// </summary>
    void ScheduleCompaction(string projectId, string continuation, string? instructions);

    /// <summary>
    /// The fleet's <c>send</c>: a reply, as <see cref="ReplyAndResumeAsync"/> without answering what is pending, except
    /// that a session waiting on the user (a permission prompt, a question) has it held, labelled with its sender
    /// (<paramref name="senderId"/>, a session; null for the server's credential), and gets it once it can take input.
    /// </summary>
    Task<Delivery> SendOrHoldAsync(string projectId, string text, string? senderId);

    /// <summary>The project's last <paramref name="turns"/> replies, oldest first: see <see cref="OutputLog.LastRepliesAsync"/>.</summary>
    Task<IReadOnlyList<AssistantReply>> LastRepliesAsync(string projectId, int turns);

    /// <summary>The project's output before <paramref name="beforeOffset"/>, in <paramref name="generation"/>: see <see cref="GodMode.Shared.Hubs.IProjectHub.GetEarlierOutput"/>.</summary>
    Task<EarlierOutput> EarlierOutputAsync(string projectId, string generation, long beforeOffset);

    /// <summary>
    /// Every project that needs the user, oldest first (hub GetAttention), but a child's Finished and Review, which are
    /// its parent's business (<see cref="Attention.IsTheUsers"/>).
    /// </summary>
    AttentionItem[] GetAttention();

    /// <summary>Every project's attention item, oldest first, children's Finished and Review too: the fleet's view.</summary>
    AttentionItem[] GetAllAttention();

    /// <summary>The user has seen what the project needs: its result, review, question in plain text, error or escalation (hub MarkSeen).</summary>
    Task MarkSeenAsync(string projectId);

    /// <summary>The user opened the project: what is on screen where they land is seen, by kind (hub MarkOpened, <see cref="Attention.Opened"/>).</summary>
    Task MarkOpenedAsync(string projectId);

    /// <summary>Sets how much the project may interrupt the user, in its settings.json (hub SetImportance, issue #438).</summary>
    Task SetImportanceAsync(string projectId, Importance importance);

    /// <summary>Hides the project from the app's list, or shows it again, in its settings.json (hub SetHidden, issue #598).</summary>
    Task SetHiddenAsync(string projectId, bool hidden);

    /// <summary>
    /// The fleet's <c>escalate</c>: the session asks the user to decide <paramref name="text"/>, an
    /// <see cref="AttentionKind.Escalation"/> on it until the user has seen it. Replaces one it asked before.
    /// Refused (<see cref="ArgumentException"/>) for an empty text, one over <see cref="SessionInbox.MaxTextLength"/>,
    /// or a <paramref name="url"/> that is not an http(s) URL.
    /// </summary>
    Task EscalateAsync(string projectId, string text, string? url);

    /// <summary>Answers the project's pending permission prompt <paramref name="requestId"/> (hub RespondToPermission).</summary>
    Task RespondToPermissionAsync(string projectId, string requestId, PermissionDecision decision);

    /// <summary>What the project's pending permission prompt <paramref name="requestId"/> would run (hub GetPermissionDetail).</summary>
    Task<PermissionDetail> GetPermissionDetailAsync(string projectId, string requestId);

    /// <summary>Answers the project's pending question <paramref name="requestId"/> (hub AnswerQuestion).</summary>
    Task AnswerQuestionAsync(string projectId, string requestId, IReadOnlyDictionary<string, string> answers);

    /// <summary>
    /// Stops a running project.
    /// </summary>
    Task StopProjectAsync(string projectId);

    /// <summary>"Send anyway" (issue #623): sends a session its account's rate limit holds on now; refused for one no limit holds.</summary>
    Task SendAnywayAsync(string projectId);

    /// <summary>
    /// Resumes a stopped project using its existing session.
    /// </summary>
    Task ResumeProjectAsync(string projectId);

    /// <summary>
    /// Subscribes a client connection to project output, as <see cref="GodMode.Shared.Hubs.IProjectHub.SubscribeProject"/>.
    /// </summary>
    Task SubscribeProjectAsync(string projectId, long outputOffset, string subscriptionId, string? generation, string connectionId);

    /// <summary>
    /// Unsubscribes a client connection from project output: it leaves the live group, after any
    /// subscribe the connection made before.
    /// </summary>
    Task UnsubscribeProjectAsync(string projectId, string connectionId);

    /// <summary>
    /// Deletes a project: stops it, runs its delete script, and removes its working folder, or, for a
    /// session that shares its folder, moves only its state to the folder's trash (<see cref="DeleteProjectResult.Trashed"/>).
    /// </summary>
    Task<DeleteProjectResult> DeleteProjectAsync(string projectId, bool force = false);

    /// <summary>
    /// The fleet's <c>delete_session</c>: <see cref="DeleteProjectAsync"/>, never forced, of one of the caller's descendants by
    /// the server's record of each parent, and only one that is done. Refused, saying why, for the caller itself, a
    /// session that is not its descendant, one that works or waits on the user, one with children of its own, and one
    /// whose pull request is still open; and, as the user's delete is, when the root's delete script fails.
    /// </summary>
    Task<DeleteProjectResult> DeleteChildAsync(string callerId, string projectId);

    /// <summary>
    /// Brings a trashed session back under the same ID, Stopped, and pushes it as ProjectCreated: see
    /// <see cref="GodMode.Shared.Hubs.IProjectHub.RestoreProject"/> for when it refuses.
    /// </summary>
    Task<ProjectStatus> RestoreProjectAsync(string projectId);

    /// <summary>The root's folders no session works in: see <see cref="GodMode.Shared.Hubs.IProjectHub.ListUnmanaged"/>.</summary>
    Task<UnmanagedFolder[]> ListUnmanagedAsync(string profileName, string rootName);

    /// <summary>The issue as the root's issueInfo script reports it: see <see cref="GodMode.Shared.Hubs.IProjectHub.DescribeIssue"/>.</summary>
    Task<IssueInfo?> DescribeIssueAsync(string profileName, string rootName, string issue);

    /// <summary>Makes a session of a folder that exists in the root: see <see cref="GodMode.Shared.Hubs.IProjectHub.AdoptFolder"/>.</summary>
    Task<ProjectStatus> AdoptFolderAsync(string profileName, string rootName, string path, string? actionName, Dictionary<string, System.Text.Json.JsonElement>? inputs);

    /// <summary>Takes the session out of GodMode, its folder kept: see <see cref="GodMode.Shared.Hubs.IProjectHub.ForgetProject"/>.</summary>
    Task<DeleteProjectResult> ForgetProjectAsync(string projectId);

    /// <summary>
    /// Cleans up resources for a disconnected client.
    /// </summary>
    Task CleanupConnectionAsync(string connectionId);

    /// <summary>
    /// Recovers projects from disk on startup, then keeps the roots live: from then on a poll
    /// (<c>RootsPollSeconds</c>) and a reload of the config read them again, push
    /// <c>RootsChanged</c> when they changed, recover the sessions of a root that appears and let those
    /// of a root that goes leave the list once they have no claude.
    /// </summary>
    Task RecoverProjectsAsync();

    /// <summary>
    /// After recovery, once the server is listening: carries on with every project the last
    /// shutdown stopped while it was active (<see cref="ProjectStatus.StateAtShutdown"/>), as its
    /// root's <c>resumeOnRestart</c> and <c>resumePrompt</c> say.
    /// </summary>
    Task ResumeInterruptedProjectsAsync();

    // ── Events ──

    /// <summary>
    /// Fired when a project transitions to Idle state (completed).
    /// The pipeline engine subscribes to this to advance pipeline stages.
    /// </summary>
    event Func<string, Task>? OnProjectCompleted;

    // ── The MCP endpoint (a project's claude) ──

    /// <summary>The project whose latest launch was issued <paramref name="token"/>, or null.</summary>
    ProjectInfo? ValidateProjectToken(string projectId, string token);

    /// <summary>
    /// Whether the project has the fleet's tools now: its action as it was started, in the root's config read
    /// now, says <c>"fleetTools": true</c>, or <c>"grantable"</c> and its starter granted them. Its own files
    /// never grant them. The fleet's endpoint asks on every call made with a project token.
    /// </summary>
    bool HasFleetTools(string projectId);

    /// <summary>
    /// Who is the parent of the sessions the project starts with the fleet's <c>start_session</c>: its action as it was
    /// started, in the root's config read now, says <c>"fleetChildren"</c> (issue #431). <c>start_session</c> asks on every call.
    /// </summary>
    FleetChildren FleetChildrenOf(string projectId);

    /// <summary>
    /// The MCP permission_prompt tool: waits until the user answers, and returns what claude gets.
    /// Canceled by <paramref name="aborted"/> when claude cancels the call or its connection drops.
    /// </summary>
    Task<PermissionPromptResult> RequestPermissionAsync(string projectId, PermissionPromptRequest request, CancellationToken aborted);
}
