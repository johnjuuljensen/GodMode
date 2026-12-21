using System.Text.Json;
using GodMode.Shared.Enums;
using GodMode.Shared.Models;

namespace GodMode.Shared.Hubs;

/// <summary>
/// Interface for SignalR hub methods that clients can invoke on the server.
/// </summary>
public interface IProjectHub
{
    /// <summary>
    /// Lists all server-defined profiles.
    /// </summary>
    Task<ProfileInfo[]> ListProfiles();

    /// <summary>
    /// Lists all available project roots with their input schemas.
    /// </summary>
    Task<ProjectRootInfo[]> ListProjectRoots();

    /// <summary>
    /// The usage of every Claude account this server's sessions have reported on since it started (issue #600), one per
    /// account; <see cref="ProjectRootInfo.Account"/> and <see cref="ProfileInfo.Account"/> say whose a root's or profile's is.
    /// <see cref="IProjectHubClient.UsageChanged"/> pushes the same list whenever a reading changes.
    /// </summary>
    Task<AccountUsage[]> GetUsage();

    /// <summary>
    /// Lists all projects.
    /// </summary>
    Task<ProjectSummary[]> ListProjects();

    /// <summary>
    /// Gets the status of a specific project.
    /// </summary>
    Task<ProjectStatus> GetStatus(string projectId);

    /// <summary>
    /// Creates a new project using config-driven workflow.
    /// </summary>
    /// <param name="profileName">Name of the profile the root belongs to.</param>
    /// <param name="projectRootName">Name of the project root.</param>
    /// <param name="actionName">Name of the create action to use, or null for the default action.</param>
    /// <param name="inputs">
    /// Form inputs from the dynamic form. <c>__parentId</c> (<see cref="Models.CreateProjectRequest.ParentInput"/>),
    /// a string, names the session starting this one, its <see cref="Models.ProjectStatus.ParentId"/>: one
    /// this server tracks, else the create is refused. An input, not a parameter, so a caller that names
    /// no parent calls as it did.
    /// </param>
    /// <returns>
    /// The project created; for an action that starts no session (<c>"session": false</c>), no project
    /// and the script's message. Progress comes as <c>CreationProgress</c> until this returns.
    /// </returns>
    Task<CreateProjectResult> CreateProject(string profileName, string projectRootName, string? actionName, Dictionary<string, JsonElement> inputs);

    /// <summary>
    /// Sends input to a project.
    /// </summary>
    Task SendInput(string projectId, string input);

    /// <summary>
    /// Stops a running project.
    /// </summary>
    Task StopProject(string projectId);

    /// <summary>
    /// Resumes a stopped project using its existing session.
    /// </summary>
    Task ResumeProject(string projectId);

    /// <summary>
    /// "Send anyway" (issue #623): sends a session its account's rate limit holds on now, with what was held for it, without
    /// waiting for the reset; for a change the server cannot see, such as an API key. If claude is refused again, the
    /// session is held again. Refused for a session no limit holds.
    /// </summary>
    Task SendAnyway(string projectId);

    /// <summary>
    /// Answers the project's <see cref="ProjectStatus.PendingPermission"/>: the tool call runs, or
    /// claude is told it was denied. Fails when the project has no pending request with that id
    /// (it was answered already, or claude stopped waiting), and when another answer to it, from
    /// another client, came first: only one answer succeeds.
    /// </summary>
    Task RespondToPermission(string projectId, string requestId, PermissionDecision decision);

    /// <summary>
    /// Everything the project's pending permission request <paramref name="requestId"/> would run, to
    /// show before it is allowed. Fails as <see cref="RespondToPermission"/> does when the request is
    /// not pending, or is a question.
    /// </summary>
    Task<PermissionDetail> GetPermissionDetail(string projectId, string requestId);

    /// <summary>
    /// Answers the project's <see cref="ProjectStatus.PendingQuestion"/>. <paramref name="answers"/>
    /// maps each <see cref="QuestionItem.Question"/> to the chosen label (labels joined with ", " for
    /// a multi-select) or to the user's own text. Fails as <see cref="RespondToPermission"/> does.
    /// </summary>
    Task AnswerQuestion(string projectId, string requestId, Dictionary<string, string> answers);

    /// <summary>
    /// Every project on this server that needs the user, oldest <see cref="AttentionItem.Since"/>
    /// first, one item per project. <see cref="IProjectHubClient.AttentionChanged"/> pushes the
    /// same list whenever it changes.
    /// </summary>
    Task<AttentionItem[]> GetAttention();

    /// <summary>
    /// The user has seen what the project needs: its last result (<see cref="Enums.AttentionKind.Finished"/>), its
    /// <see cref="Enums.AttentionKind.Review"/>, its question in plain text (<see cref="Enums.AttentionKind.Question"/>
    /// with no <see cref="AttentionItem.Question"/>) or its <see cref="Enums.AttentionKind.Error"/>, which leave
    /// <see cref="GetAttention"/> until there is a new one. Changes no state: a seen question still waits for its
    /// reply. Persisted, so it holds after a server restart. A pending permission or AskUserQuestion stays, as only an
    /// answer clears it, but is <see cref="AttentionItem.Acknowledged"/>.
    /// </summary>
    Task MarkSeen(string projectId);

    /// <summary>
    /// The user opened the project (issue #592): its view is in front, in a focused window or the app in the foreground.
    /// What its item points at is seen when it is on screen where the user lands, by kind: its last result
    /// (<see cref="Enums.AttentionKind.Finished"/>), its question in plain text, and an
    /// <see cref="Enums.AttentionKind.Escalation"/> no turn has started after, as <see cref="MarkSeen"/> sees them; a
    /// pending permission or AskUserQuestion is <see cref="AttentionItem.Acknowledged"/>. An earlier escalation, an
    /// <see cref="Enums.AttentionKind.Error"/> and a <see cref="Enums.AttentionKind.Review"/>, which the view does not
    /// show where the user lands, stay. Changes no state.
    /// </summary>
    Task MarkOpened(string projectId);

    /// <summary>
    /// Sets how much the project may interrupt the user (issue #438), in its <c>settings.json</c>, so every client and voice
    /// agree. Its <see cref="IProjectHubClient.StatusChanged"/> and <see cref="IProjectHubClient.AttentionChanged"/> follow.
    /// </summary>
    Task SetImportance(string projectId, Importance importance);

    /// <summary>
    /// Hides the project from the app's list, or shows it again (issue #598), in its <c>settings.json</c>, so every client
    /// agrees: <see cref="ProjectStatus.Hidden"/>. Hiding is not muting: its attention items and its claude carry on.
    /// Its <see cref="IProjectHubClient.StatusChanged"/> follows.
    /// </summary>
    Task SetHidden(string projectId, bool hidden);

    /// <summary>
    /// Answers the project, whatever it is waiting on and whether or not its claude is running.
    /// With claude running this is <see cref="SendInput"/>: a pending permission request is denied
    /// with <paramref name="text"/> as the reason, a pending question with a single question is
    /// answered with it, and otherwise it is a new user turn. With claude not running the project is
    /// resumed with its session (as <see cref="ResumeProject"/>), sent <paramref name="text"/>, and
    /// the call returns once claude has reported its session started (<c>system/init</c>). It fails,
    /// saying why, when claude exits before that (the project is then Error, with its
    /// <see cref="ProjectStatus.LastError"/>) or does not report it within the server's timeout.
    /// </summary>
    Task ReplyAndResume(string projectId, string text);

    /// <summary>
    /// <see cref="ReplyAndResume"/> with an answer spoken and transcribed (issue #460): the server sends it to claude
    /// marked so, on a line of its own before it, so the session reads it knowing words may be misheard. A command
    /// (<c>/clear</c>) goes as it is, as a marked one would be text. A typed reply is <see cref="ReplyAndResume"/>, unmarked.
    /// It answers a pending question as <see cref="ReplyAndResume"/> does, but never a permission prompt, which is answered
    /// on screen (issue #289): with one pending it fails, saying so, sends nothing, and the prompt waits.
    /// </summary>
    Task ReplyByVoice(string projectId, string text);

    /// <summary>
    /// Asks the project for its recap (issue #513): sends it <c>/recap</c>, whose answer becomes its
    /// <see cref="ProjectStatus.Recap"/> and <see cref="ProjectStatus.RecapAt"/>, leaves its last result as it is and raises no
    /// attention item. Only to a project with no recap, whose claude runs and is idle (nothing pending, no question), and once
    /// for as long as the server tracks it, whoever asks; anything else sends nothing, and says why. No turn of the user's,
    /// and the user has not seen the last result for it. Voice asks it when the user asks about a project.
    /// </summary>
    Task<RecapAsk> AskForRecap(string projectId);

    /// <summary>
    /// Subscribes to a project's output. The server replays output.jsonl from fromOffset in
    /// <see cref="IProjectHubClient.OutputBatch"/> messages, sends
    /// <see cref="IProjectHubClient.OutputReplayComplete"/>, and only then live lines, so each line
    /// arrives once and in order. fromOffset is the offset of the last line the client has (0 for
    /// everything; an offset inside a line snaps forward to the next line), -N for the last N turns,
    /// or <see cref="FromLastCompaction"/> for the output from the last compaction on (issue #621).
    /// </summary>
    /// <param name="subscriptionId">Made up by the client, and echoed by this subscription's batches
    /// and complete, so a client that has subscribed again since can tell an older one's answer.</param>
    /// <param name="generation">The output generation the client's offset is in (null when it holds
    /// none). A positive offset in any other generation is not in this file: all of it is replayed, from 0.</param>
    Task SubscribeProject(string projectId, long fromOffset, string subscriptionId, string? generation);

    /// <summary>
    /// The <see cref="SubscribeProject"/> offset that replays from the last compaction (issue #621): from the start of the
    /// output's last <c>system/compact_boundary</c> line, so its marker is replayed too, or from 0 when it has none. What
    /// the app's chat view opens a project with when it holds nothing of it; <see cref="GetEarlierOutput"/> reads what came
    /// before. Not a turn count: <c>int.MinValue</c>, which a JavaScript number holds exactly.
    /// </summary>
    const long FromLastCompaction = int.MinValue;

    /// <summary>
    /// The output just before <paramref name="beforeOffset"/>, back to the compaction before it or the start (issue #621): what
    /// the app's "Show earlier" adds above the lines it holds, which start at <paramref name="beforeOffset"/>. Not a subscription:
    /// one bounded read, the latest lines of the part first; while <see cref="EarlierOutput.PartStart"/> is false, the next read
    /// goes on before its <see cref="EarlierOutput.FromOffset"/>. Read in <paramref name="generation"/> only: in any other (the
    /// output started over) it has no lines, and names the generation it is. Fails for a project the server does not track, and
    /// for an offset inside a line.
    /// </summary>
    Task<EarlierOutput> GetEarlierOutput(string projectId, string generation, long beforeOffset);

    /// <summary>
    /// What claude said in the project's last <c>turns</c> turns, oldest first, read from its
    /// <c>output.jsonl</c> whatever the project waits on, or whether it waits at all: the read the fleet's
    /// <c>read</c> tool gives. The last turn may be unfinished while claude works on it. Fewer when it has had
    /// fewer turns, none before its first. Fails for a project the server does not track, and for
    /// <paramref name="turns"/> outside 1 to <see cref="MaxReplyTurns"/>.
    /// </summary>
    Task<AssistantReply[]> GetLastReplies(string projectId, int turns);

    /// <summary>The most turns <see cref="GetLastReplies"/> reads at once, as the fleet's <c>read</c> does.</summary>
    const int MaxReplyTurns = 20;

    /// <summary>
    /// Unsubscribes from output events from a project.
    /// </summary>
    Task UnsubscribeProject(string projectId);

    /// <summary>
    /// Deletes a project: stops it, runs its root's delete script (<paramref name="force"/> is passed
    /// to it as <c>GODMODE_FORCE</c>), which may refuse, and then removes its files. A session that
    /// shares its working folder loses only its state, moved to the folder's <c>.godmode/trash/</c>
    /// (<see cref="DeleteProjectResult.Trashed"/>); any other loses its working folder.
    /// From its start until <see cref="IProjectHubClient.ProjectDeleted"/> the session is <see cref="ProjectStatus.Deleting"/>,
    /// the script's lines go out as <see cref="IProjectHubClient.CreationProgress"/>, and a second delete is refused as
    /// already being deleted. Files that would not go once the session had left the list are reported in
    /// <see cref="DeleteProjectResult.Left"/>, and the delete still succeeds.
    /// </summary>
    Task<DeleteProjectResult> DeleteProject(string projectId, bool force = false);

    /// <summary>
    /// Undoes a delete that trashed the session (<see cref="DeleteProjectResult.Trashed"/>): its state
    /// goes back to <c>.godmode/sessions/</c> and it is tracked again, Stopped, under the same ID, pushed
    /// as <see cref="IProjectHubClient.ProjectCreated"/>. Its delete script is not undone. It fails, and
    /// changes nothing, when the session is not in the trash (purged, or never trashed), when its root
    /// is no longer listed under the profile and name in its ID (removed, or renamed), or when its
    /// folder no longer takes it.
    /// </summary>
    Task<ProjectStatus> RestoreProject(string projectId);

    // ── Adopting folders ──

    /// <summary>
    /// The folders of a root that GodMode does not manage, read now (nothing is cached): its <c>list</c>
    /// script's candidates, or, with none, its immediate subfolders but its own and the hidden ones. A
    /// folder a session works in (tracked, or with its state in <c>.godmode/sessions/</c>) is never one.
    /// Fails, saying why, when the root is not listed, or its script fails, times out or prints anything
    /// but the documented JSON.
    /// </summary>
    Task<UnmanagedFolder[]> ListUnmanaged(string profileName, string projectRootName);

    /// <summary>
    /// The issue's title and labels, as the root's <c>issueInfo</c> script reports them (run now, with the issue in
    /// <c>GODMODE_INPUT_ISSUE</c>), or null when the root has no such script. Voice checks the action it reads back
    /// against them (#473). Fails, saying why, when the root is not listed, or its script fails, times out or prints
    /// anything but the documented JSON.
    /// </summary>
    Task<IssueInfo?> DescribeIssue(string profileName, string projectRootName, string issue);

    /// <summary>
    /// Makes a session of a folder that exists in the root (<see cref="UnmanagedFolder.Path"/>), as it is:
    /// no folder is made, and nothing in it is changed but its <c>.godmode/</c>. With an action that says
    /// <c>"adopt": true</c> its create script alone runs, with <c>GODMODE_ADOPT=true</c>, to name the
    /// session (<c>project_name</c>, <c>kind</c>, <c>project_prompt</c>); with any other action, or none,
    /// no script runs, and the session is <paramref name="inputs"/>' <c>name</c> (else the folder's) and
    /// <c>kind</c> (else the action's). With no prompt it starts idle, waiting for its first message.
    /// Refused, changing nothing, for a path that is not an immediate subfolder of the root, or a folder
    /// a session is in. Pushed as <see cref="IProjectHubClient.ProjectCreated"/>.
    /// </summary>
    /// <param name="actionName">The root's action the session is of (its environment, arguments and delete), or null for its first.</param>
    Task<ProjectStatus> AdoptFolder(string profileName, string projectRootName, string path, string? actionName, Dictionary<string, JsonElement>? inputs);

    /// <summary>
    /// Takes the session out of GodMode and leaves its folder be: it is stopped, no delete script runs,
    /// and only its state moves to the folder's <c>.godmode/trash/</c>, which
    /// <see cref="RestoreProject"/> brings back, as it was, until the trash is purged. Pushed as
    /// <see cref="IProjectHubClient.ProjectDeleted"/>.
    /// </summary>
    Task<DeleteProjectResult> ForgetProject(string projectId);
}
