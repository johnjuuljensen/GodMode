using System.Text.Json.Serialization;
using GodMode.Shared.Enums;

namespace GodMode.Shared.Models;

/// <summary>
/// Detailed status information about a project.
/// </summary>
/// <param name="Id">The session's identifier, <c>{profile}/{root}/{id}</c>, with its id (<c>260929-feat-left-list-k7q2</c>), the name of its state folder, <c>.godmode/sessions/{id}/</c>. Opaque to clients, which pass it back as received; not the folder name.</param>
/// <param name="Name">The project name.</param>
/// <param name="State">The current state of the project.</param>
/// <param name="CreatedAt">The timestamp when the project was created.</param>
/// <param name="UpdatedAt">The timestamp when the project was last updated.</param>
/// <param name="CurrentQuestion">The current question waiting for input, if any.</param>
/// <param name="Metrics">Project metrics.</param>
/// <param name="Git">Git status information, if available.</param>
/// <param name="Tests">Test status information, if available.</param>
/// <param name="OutputOffset">The byte offset in output.jsonl after its last line: what a client that has all the output resumes from.</param>
/// <param name="RootName">The name of the project root this project belongs to.</param>
/// <param name="Model">The Claude model the session was started with. Used on resume so the session keeps running on the same model regardless of the current root config or machine default.</param>
/// <param name="Effort">The claude effort level the session was started with, kept and used on resume as <paramref name="Model"/> is. Empty when it was started at claude's own default; null only for a session created before effort was kept, which takes its action's.</param>
/// <param name="PendingPermission">The tool call waiting for the user to allow or deny it, while the project is <see cref="ProjectState.WaitingPermission"/>. Null otherwise.</param>
/// <param name="PendingQuestion">The AskUserQuestion waiting for the user's answer, while the project is <see cref="ProjectState.WaitingInput"/> on it. Null otherwise.</param>
/// <param name="LastError">Why the project is in <see cref="ProjectState.Error"/>: the last lines claude wrote to stderr before it exited, or an error result's text. Null otherwise.</param>
/// <param name="PullRequest">The pull request the project's work became, as its root's <c>status</c> script last reported it. Null when there is none, or the root has no status script.</param>
/// <param name="StateAtShutdown">
/// What the project was doing when a server shutdown stopped it (<see cref="ProjectState.Running"/>,
/// <see cref="ProjectState.WaitingInput"/> or <see cref="ProjectState.WaitingPermission"/>), so the next
/// start carries on with it. Null when the project was not active then, was stopped by the user, or
/// has been launched or resumed since.
/// </param>
/// <param name="Kind">What kind of session it is (<c>bug</c>, <c>feat</c>, <c>experiment</c>, <c>chat</c>…): its create script's <c>kind</c>, else its action's name, as its id has it (lowercase <c>[a-z0-9-]</c>). The app labels the session with it.</param>
/// <param name="ActionName">The action the session was created with, as its <c>settings.json</c> says: the app finds the action's <see cref="CreateActionInfo.Transient"/> by it.</param>
/// <param name="SharedFolder">
/// Whether the session shares its working folder (its <c>settings.json</c>'s <c>sharedFolder</c>, or one
/// that cannot be read): its delete removes only its state, into the folder's trash, and
/// <see cref="Hubs.IProjectHub.RestoreProject"/> can bring it back. Otherwise the delete removes the working folder.
/// </param>
/// <param name="Adopted">
/// Whether the session was adopted (<see cref="Hubs.IProjectHub.AdoptFolder"/>, its <c>settings.json</c>'s
/// <c>adopted</c>): its folder was there before it, so the app offers <see cref="Hubs.IProjectHub.ForgetProject"/>
/// beside its delete, which keeps the folder.
/// </param>
/// <param name="ParentId">
/// The <see cref="Id"/> of the session that started this one, on the same server, set at its create and
/// kept for its life; null for a top-level session. Metadata only: the parent's stop or delete leaves its
/// children as they are, so it may name a session that is gone, which the app shows as top level.
/// </param>
/// <param name="SlashCommands">
/// The slash commands GodMode sends to the session's claude, without their <c>/</c>: <c>clear</c>, <c>compact</c>,
/// <c>context</c> and the skills its claude's last <c>system/init</c> listed. What the app's composer completes.
/// Null until claude has started its session once.
/// </param>
/// <param name="ClaudeCommands">
/// Every slash command the session's claude's last <c>system/init</c> listed (its built-ins and skills), without
/// their <c>/</c>. Input that starts with one that is not in <paramref name="SlashCommands"/> is refused, and
/// never reaches claude. Null until claude has started its session once.
/// </param>
/// <param name="SpokenSummary">
/// The session's own spoken version of its last turn's reply: the text of the <c>speak</c> call that turn made in its
/// main conversation, which the server accepted (issue #384). Set with <paramref name="LastResult"/> as the turn ends,
/// null for a turn that made none or ended in error, and cleared as the next turn starts. Plain text of at most about
/// 300 characters, for voice to say word for word; the whole reply stays in the transcript.
/// </param>
/// <param name="CreateFailed">
/// Whether the session is a create that failed before its launch (issue #448): it is <see cref="ProjectState.Error"/>
/// with the create's failure as its <paramref name="LastError"/>, has no state and no claude, and takes no input. A delete
/// is all that is left for it; it is in the server's memory only, so a restart drops it. Left out of the JSON when false.
/// </param>
/// <param name="QuietResult">
/// Whether <paramref name="LastResult"/> ended a quiet turn (issue #401): its action has <c>quietTurns</c>, and the user
/// did not start the turn, so its end raises no <see cref="AttentionKind.Finished"/>. The result still shows as the
/// session's last. Left out of the JSON when false.
/// </param>
/// <param name="UnseenResult">
/// The last turn end that raised <see cref="AttentionKind.Finished"/>, while quiet turns have ended after it and the
/// user has not seen it: its Finished stays, with its own result, until the user sees it. Null otherwise.
/// </param>
/// <param name="Escalation">
/// What the session, an overseer, last asked the user to decide (its fleet tool <c>escalate</c>, issue #401): an
/// <see cref="AttentionKind.Escalation"/> whatever turns end after it, until the user has seen it: <see cref="Hubs.IProjectHub.MarkSeen"/>
/// or the user's own input clears it (null), and nothing else does, the fleet's send and a resume included. Null when there is none.
/// </param>
/// <param name="Importance">
/// How much the session may interrupt the user (issue #438): its <c>settings.json</c>'s, not status.json's. Set at its create
/// from its action's <c>importance</c>, and by <see cref="Hubs.IProjectHub.SetImportance"/>.
/// </param>
/// <param name="Recap">
/// The session's one-line recap of where it stands (issue #466), as opposed to its turn's reply: the <c>recap</c> of the
/// last <c>speak</c> call of its main conversation that the server accepted with one. Set as the call's result is read,
/// mid-turn, and kept until the session gives another: a turn's start, its end or its error does not clear it, so a
/// running session has one too. Plain text voice can say; null until the session has given one.
/// </param>
/// <param name="RecapAt">When the session last gave <paramref name="Recap"/>.</param>
/// <param name="Outcome">
/// How the session said its last turn ended (issue #467): the <c>outcome</c> of the <c>speak</c> call that turn made in
/// its main conversation, which the server accepted. Set with <paramref name="LastResult"/> as the turn ends, null for a
/// turn that gave none or ended in error, and cleared as the next turn starts, as <paramref name="SpokenSummary"/> is.
/// What it counts as is <see cref="EffectiveOutcome"/>.
/// </param>
/// <param name="LastOutputAt">
/// When the session's main conversation last wrote a line (issue #468): an assistant message, a tool result or a turn's
/// end, a subagent's lines not counted. Its activity, where <paramref name="UpdatedAt"/> changes on every status write.
/// Kept in memory as each line comes, as <paramref name="OutputOffset"/> is: status.json carries it when something else
/// changes, at the latest as the turn ends. Null until the session has written a line since it was recorded.
/// </param>
/// <param name="Progress">
/// How far the session's work has got (issue #545), as its root's <c>status</c> script last reported it beside
/// <paramref name="PullRequest"/>: an epic's sub-issues resolved, out of all of them. Null when the script reports none.
/// </param>
/// <param name="BackgroundTasks">
/// What the session's claude runs in the background (issue #432): its subagents, shells, monitors and workflows that run
/// on while its turn has ended, as claude's last <c>system/background_tasks_changed</c> listed them, each with its last
/// step. Null when there are none. Cleared when claude exits or is stopped, which ends them, and when a server start finds
/// the session with no process; not by a <c>/clear</c>, which they outlive. The app shows an idle session with them as
/// working in the background.
/// </param>
/// <param name="Deleting">
/// Whether the session is being deleted (issue #599): set before its delete stops it and runs its root's delete script,
/// which may take minutes, and kept until <see cref="Hubs.IProjectHubClient.ProjectDeleted"/>, or cleared when the delete
/// fails and the session stays. A second delete meanwhile is refused as already being deleted. The app shows the session
/// as going, with the script's <see cref="Hubs.IProjectHubClient.CreationProgress"/>, and takes nothing for it. A server
/// reads it as false: a delete never outlives the server that ran it. Left out of the JSON when false.
/// </param>
/// <param name="Hidden">
/// Whether the user hid the session (issue #598): its <c>settings.json</c>'s, not status.json's, set by
/// <see cref="Hubs.IProjectHub.SetHidden"/>. The app folds it under its group's older sessions whatever its state, unless
/// it is open or needs the user. Nothing else changes: its claude, its attention items and its pull request carry on.
/// Left out of the JSON when false.
/// </param>
/// <param name="RateLimited">
/// The account's rate limit holds the session (issue #596): its turn was stopped by a <c>rate_limit_event</c> rejection
/// (<see cref="RateLimitHold.Stopped"/>), or what was sent to it, or its create's prompt, waits for the limit to reset
/// (<see cref="RateLimitHold.Held"/>). The server sends it on at <see cref="RateLimitHold.Until"/>, plus a margin, and
/// clears it; a stop by the user clears it, and nothing is sent. Kept in status.json, so a restart keeps the schedule.
/// The app shows the session as limited until then. Null when no limit holds it.
/// </param>
/// <param name="AccountNotice">
/// What one session tells of its account's rate limit (issue #596), for all the sessions under it: the session whose
/// rejection marked the account limited carries it, so the user hears of the limit once per account, not once per
/// session. Its hit ("Kappe hit its five-hour limit; resumes at 15:50"), then its reset. An
/// <see cref="AttentionKind.RateLimited"/> item while it is newer than the session's last result and the user has not seen it.
/// </param>
public record ProjectStatus(
    string Id,
    string Name,
    ProjectState State,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? CurrentQuestion,
    ProjectMetrics Metrics,
    GitStatus? Git,
    TestStatus? Tests,
    long OutputOffset,
    string? RootName = null,
    string? ProfileName = null,
    string? Model = null,
    string? LastError = null,
    PendingPermission? PendingPermission = null,
    PendingQuestion? PendingQuestion = null,
    string? LastResult = null,
    DateTime? LastResultAt = null,
    DateTime? QuestionAt = null,
    DateTime? SeenAt = null,
    PullRequestStatus? PullRequest = null,
    ProjectState? StateAtShutdown = null,
    string? Kind = null,
    string? ActionName = null,
    bool SharedFolder = false,
    bool Adopted = false,
    string? Effort = null,
    string? ParentId = null,
    IReadOnlyList<string>? SlashCommands = null,
    IReadOnlyList<string>? ClaudeCommands = null,
    string? SpokenSummary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CreateFailed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool QuietResult = false,
    TurnResult? UnseenResult = null,
    Escalation? Escalation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Importance Importance = Importance.Normal,
    string? Recap = null,
    DateTime? RecapAt = null,
    TurnOutcome? Outcome = null,
    DateTime? LastOutputAt = null,
    IReadOnlyList<BackgroundTask>? BackgroundTasks = null,
    WorkProgress? Progress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Deleting = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Hidden = false,
    RateLimitHold? RateLimited = null,
    AccountNotice? AccountNotice = null
)
{
    /// <summary>
    /// What the last turn's end counts as (issue #467): <see cref="TurnOutcome.Done"/> once the session's pull request is
    /// merged, whatever the session said, else its <see cref="Outcome"/>.
    /// </summary>
    [JsonIgnore]
    public TurnOutcome? EffectiveOutcome => PullRequest?.State == PullRequestState.Merged ? TurnOutcome.Done : Outcome;

    /// <summary>
    /// Whether the user has seen <see cref="CurrentQuestion"/> (issue #592): <see cref="SeenAt"/> is at or after it was
    /// asked. The project may still hold it for a reply to answer, but it needs the user no more.
    /// </summary>
    [JsonIgnore]
    public bool QuestionSeen => CurrentQuestion != null && (QuestionAt ?? UpdatedAt) <= (SeenAt ?? DateTime.MinValue);
}

/// <summary>A turn's end, as <see cref="ProjectStatus.UnseenResult"/> keeps it.</summary>
/// <param name="At">When it ended.</param>
/// <param name="Result">Its result, as <see cref="ProjectStatus.LastResult"/> had it.</param>
/// <param name="Spoken">Its spoken reply, as <see cref="ProjectStatus.SpokenSummary"/> had it.</param>
/// <param name="Outcome">How the session said it ended, as <see cref="ProjectStatus.Outcome"/> had it.</param>
public record TurnResult(DateTime At, string? Result, string? Spoken = null, TurnOutcome? Outcome = null);

/// <summary>What the account's rate limit holds of a session (issue #596): <see cref="ProjectStatus.RateLimited"/>.</summary>
/// <param name="Until">When the limit resets: the rejection's <c>resetsAt</c>. The server sends the session on after it.</param>
/// <param name="Window">Which limit it is, as claude's <c>rateLimitType</c> names it (<c>five_hour</c>, <c>seven_day</c>, …); null when it named none.</param>
/// <param name="Since">When it was held: the rejection, or the first input held.</param>
/// <param name="Stopped">
/// Whether the limit stopped the session's turn: it is sent a continuation at the reset, when nothing of the user's is
/// <paramref name="Held"/>. Left out of the JSON when false.
/// </param>
/// <param name="Held">The user's input, or its create's prompt, held for the reset, sent then in place of the continuation; null when none.</param>
/// <param name="Login">
/// Who was logged in to the account when it was held (issue #623): its <c>oauthAccount.accountUuid</c>, null when nobody
/// was. Once another login replaces it, the session is sent on at once, as at the reset.
/// </param>
/// <param name="Account">What the account is shown as (#623): the email logged in to it, else its config dir's folder name.</param>
public record RateLimitHold(DateTime Until, string? Window, DateTime Since,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Stopped = false,
    string? Held = null,
    string? Login = null,
    string? Account = null);

/// <summary>What a session tells of its account's rate limit: <see cref="ProjectStatus.AccountNotice"/>.</summary>
/// <param name="At">When: the limit was hit, or reset.</param>
/// <param name="Text">What to show or say, e.g. "Kappe hit its five-hour limit; resumes at 15:50".</param>
public record AccountNotice(DateTime At, string Text);

/// <summary>A decision an overseer asked the user for: <see cref="ProjectStatus.Escalation"/>.</summary>
/// <param name="At">When it asked.</param>
/// <param name="Text">What the user is to decide.</param>
/// <param name="Url">Where to decide it (an issue or a pull request), if it gave one.</param>
/// <param name="Earlier">
/// Whether a turn has started since it asked (issue #592): it is then above that turn in the output, where the user who
/// opens the project does not land, so opening the project leaves it. Left out of the JSON when false.
/// </param>
public record Escalation(DateTime At, string Text, string? Url = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Earlier = false);
