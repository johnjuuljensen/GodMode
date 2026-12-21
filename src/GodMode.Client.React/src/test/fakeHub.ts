/**
 * A GodModeHub stand-in that serves fixed lists and records what the client sends. Tests drive the
 * server's pushes through `callbacks`, a subscription's replay through its `Replay` (answered when,
 * and in the order, the test says), and the connection's life through drop(), reconnect() and
 * failConnect. Each test file still mocks '../signalr/hub' and '../services/hostApi' itself (vi.mock
 * is hoisted per file).
 */
import type { ConnectionState, EarlierOutputRead, HubCallbacks, OutputMessage } from '../signalr/hub';
import type {
  AccountUsage, CreateProjectResult, DeleteProjectResult, PermissionDecision, PermissionDetail, ProjectSummary, ProjectRootInfo, ProfileInfo, ProjectState, ProjectStatus, ServerInfo,
  UnmanagedFolder, Importance,
} from '../signalr/types';
import { parseClaudeMessage } from '../signalr/parseMessage';
import { useAppStore, type ServerConnection } from '../store';

/** An assistant line whose text is `at <offset>`, with the byte offset after it. */
export const line = (offset: number): OutputMessage => ({
  offset,
  message: parseClaudeMessage(JSON.stringify({ type: 'assistant', message: { content: [{ type: 'text', text: `at ${offset}` }] } })),
});

/** The text of each message, as `line` wrote it: `at <offset>`. */
export const texts = (messages: { contentItems: { text?: string }[] }[] | undefined) =>
  (messages ?? []).map(m => m.contentItems[0]?.text);

/**
 * One SubscribeProject the server received. Nothing is answered until the test says: its batches and
 * its complete land when, and in the order, the test calls them, after newer subscriptions if it likes.
 * Each carries the subscription's id, and the generation the fake server's file is in when it is sent.
 */
export class Replay {
  private readonly hub: FakeHub;
  readonly projectId: string;
  readonly fromOffset: number;
  readonly subscriptionId: string;
  /** The generation the client said its offset is in. */
  readonly generation: string | null;
  constructor(hub: FakeHub, projectId: string, fromOffset: number, subscriptionId: string, generation: string | null) {
    this.hub = hub;
    this.projectId = projectId;
    this.fromOffset = fromOffset;
    this.subscriptionId = subscriptionId;
    this.generation = generation;
  }

  /** Replayed lines, covering output.jsonl from fromOffset to the last line's offset: `line(n)` for a number. */
  batch(fromOffset: number, lines: (number | OutputMessage)[]) {
    this.hub.callbacks.onOutputBatch?.(this.projectId, this.subscriptionId, this.hub.generationOf(this.projectId), fromOffset,
      lines.map(l => typeof l === 'number' ? line(l) : l));
  }

  complete(offset: number) {
    this.hub.callbacks.onOutputReplayComplete?.(this.projectId, this.subscriptionId, this.hub.generationOf(this.projectId), offset);
  }

  /** The whole answer: the lines in one batch from fromOffset (none if there are none), then complete at the last. */
  answer(fromOffset: number, offsets: number[]) {
    if (offsets.length > 0) this.batch(fromOffset, offsets);
    this.complete(offsets[offsets.length - 1] ?? fromOffset);
  }
}

export class FakeHub {
  callbacks: HubCallbacks = {};
  projects: ProjectSummary[];
  roots: ProjectRootInfo[];
  profiles: ProfileInfo[] = [];
  /** The accounts' usage readings getUsage answers (#600). */
  usage: AccountUsage[] = [];
  state: ConnectionState = 'disconnected';
  /** When set, connect() rejects, as against a server that cannot be reached. */
  failConnect = false;
  /** Every text sent through ReplyAndResume, and every AnswerQuestion's answers, in order. */
  replies: { projectId: string; text: string }[] = [];
  answers: { projectId: string; requestId: string; answers: Record<string, string> }[] = [];
  /** Every RespondToPermission's decision, MarkSeen and CreateProject, in order. */
  decisions: { projectId: string; requestId: string; decision: PermissionDecision }[] = [];
  seen: string[] = [];
  /** Every MarkOpened, in order (#592). */
  opened: string[] = [];
  created: { profileName: string; rootName: string; actionName: string | null; inputs: Record<string, unknown> }[] = [];
  /** What createProject answers, when not a new Running project: an action that starts no session answers with no project. */
  createResult?: CreateProjectResult;
  /** Every SubscribeProject and UnsubscribeProject that reached the server, in order. */
  subscriptions: { projectId: string; fromOffset: number }[] = [];
  /** The same subscriptions, each to be answered when the test says. Kept by resetCalls. */
  replays: Replay[] = [];
  unsubscriptions: string[] = [];
  /** How often each call reached the server. */
  calls = { connect: 0, listProjects: 0, getAttention: 0, retryNow: 0 };
  constructor(projects: ProjectSummary[], roots: ProjectRootInfo[]) {
    this.projects = projects;
    this.roots = roots;
  }

  /** Forgets what was sent so far. */
  resetCalls() {
    this.subscriptions = [];
    this.unsubscriptions = [];
    this.calls = { connect: 0, listProjects: 0, getAttention: 0, retryNow: 0 };
  }

  private setState(state: ConnectionState) {
    this.state = state;
    this.callbacks.onStateChanged?.(state);
  }

  /** As the real hub's invoke: a call on a connection that is not connected throws. */
  private invoke() {
    if (this.state !== 'connected') throw new Error("Cannot send data if the connection is not in the 'Connected' State.");
  }

  /** The connection is lost; the hub is retrying. */
  async drop() { this.setState('reconnecting'); await flush(); }
  /** A retry succeeded: a new connection, which holds no subscriptions. */
  async reconnect() { this.setState('connected'); await flush(); }

  setCallbacks(callbacks: HubCallbacks) { this.callbacks = callbacks; }
  async connect() {
    this.calls.connect++;
    if (this.failConnect) { this.state = 'disconnected'; throw new Error('unreachable'); }
    this.setState('connected');
  }
  async disconnect() { this.setState('disconnected'); }
  retryNow() { this.calls.retryNow++; }
  async listProjects() { this.invoke(); this.calls.listProjects++; return this.projects; }
  async listProjectRoots() { this.invoke(); return this.roots; }
  async listProfiles(): Promise<ProfileInfo[]> { this.invoke(); return this.profiles; }
  async getUsage(): Promise<AccountUsage[]> { this.invoke(); return this.usage; }
  async getAttention() { this.invoke(); this.calls.getAttention++; return []; }
  async subscribeProject(projectId: string, fromOffset: number, subscriptionId: string, generation: string | null) {
    this.invoke();
    // As the server does: a project it does not have cannot be subscribed to
    if (!this.projects.some(p => p.Id === projectId)) throw new Error(`Project ${projectId} not found`);
    this.subscriptions.push({ projectId, fromOffset });
    this.replays.push(new Replay(this, projectId, fromOffset, subscriptionId, generation));
  }

  /** The replays of one project's subscriptions, oldest first. */
  replaysOf(projectId: string) { return this.replays.filter(r => r.projectId === projectId); }
  /** The newest of them. */
  lastReplay(projectId: string) { return this.replaysOf(projectId).at(-1)!; }

  /** The generation of each project's output.jsonl on this server: `g1` until a test starts another. */
  generations: Record<string, string> = {};
  generationOf(projectId: string) { return this.generations[projectId] ?? 'g1'; }
  /** The project's output starts over in generation, as a /clear's does: the server pushes OutputRestarted to who follows it live. */
  restartOutput(projectId: string, generation: string) {
    this.generations[projectId] = generation;
    this.callbacks.onOutputRestarted?.(projectId, generation);
  }
  async unsubscribeProject(projectId: string) { this.invoke(); this.unsubscriptions.push(projectId); }

  /**
   * Each project's output.jsonl as GetEarlierOutput reads it (#621): its lines, `line(n)` ending at n, and where its parts
   * start (its compactions' lines; the first part starts at 0). A read takes at most `earlierReadLines` lines.
   */
  outputs: Record<string, { ends: number[]; partStarts: number[] }> = {};
  earlierReadLines = 1000;
  /** Every GetEarlierOutput, in order. */
  earlierReads: { projectId: string; generation: string; beforeOffset: number }[] = [];
  /** Run as each read is answered: a test's live lines, landing while "Show earlier" reads. */
  onEarlierRead?: () => void;
  async getEarlierOutput(projectId: string, generation: string, beforeOffset: number): Promise<EarlierOutputRead> {
    this.invoke();
    this.earlierReads.push({ projectId, generation, beforeOffset });
    await flush();
    this.onEarlierRead?.();
    if (generation !== this.generationOf(projectId)) return { generation: this.generationOf(projectId), fromOffset: beforeOffset, partStart: true, lines: [] };
    const { ends, partStarts } = this.outputs[projectId] ?? { ends: [], partStarts: [] };
    const startOf = (end: number) => ends.filter(e => e < end).at(-1) ?? 0;
    const partStart = Math.max(0, ...partStarts.filter(p => p < beforeOffset));
    const read = ends.filter(e => e <= beforeOffset && startOf(e) >= partStart).slice(-this.earlierReadLines);
    const fromOffset = read.length > 0 ? startOf(read[0]) : beforeOffset;
    return { generation, fromOffset, partStart: fromOffset === partStart, lines: read.map(line) };
  }
  /** When set, ReplyAndResume fails with it, as the server's HubException does (a slash command it does not pass). */
  refuseReply?: string;
  async replyAndResume(projectId: string, text: string) {
    this.invoke();
    if (this.refuseReply) throw new Error(`An unexpected error occurred invoking 'ReplyAndResume' on the server. HubException: ${this.refuseReply}`);
    this.replies.push({ projectId, text });
  }
  async answerQuestion(projectId: string, requestId: string, answers: Record<string, string>) {
    this.invoke();
    this.answers.push({ projectId, requestId, answers });
  }
  /** What getPermissionDetail answers, by request id; a request not in it is not pending. */
  details: Record<string, PermissionDetail> = {};
  async getPermissionDetail(projectId: string, requestId: string) {
    this.invoke();
    const detail = this.details[requestId];
    if (!detail) throw new Error(`Project ${projectId} has no pending request ${requestId}`);
    return detail;
  }
  async respondToPermission(projectId: string, requestId: string, decision: PermissionDecision) {
    this.invoke();
    this.decisions.push({ projectId, requestId, decision });
  }
  async markSeen(projectId: string) { this.invoke(); this.seen.push(projectId); }
  async markOpened(projectId: string) { this.invoke(); this.opened.push(projectId); }
  /** Every SetImportance, in order. The server pushes the project's status with it, as ProjectManager does. */
  importances: { projectId: string; importance: Importance }[] = [];
  async setImportance(projectId: string, importance: Importance) {
    this.invoke();
    this.importances.push({ projectId, importance });
    const summary = this.projects.find(p => p.Id === projectId);
    if (summary) this.callbacks.onStatusChanged?.(projectId, { ...status(projectId, summary.State), Name: summary.Name, Importance: importance });
  }
  /** Every SetHidden, in order. The server pushes the project's status with it, as ProjectManager does. */
  hiddens: { projectId: string; hidden: boolean }[] = [];
  async setHidden(projectId: string, hidden: boolean) {
    this.invoke();
    this.hiddens.push({ projectId, hidden });
    const summary = this.projects.find(p => p.Id === projectId);
    if (summary) this.callbacks.onStatusChanged?.(projectId, { ...status(projectId, summary.State), Name: summary.Name, Hidden: hidden });
  }
  /** Every SendAnyway ("Send anyway", #623), in order. The server pushes the project's status, its hold cleared. */
  sentAnyway: string[] = [];
  async sendAnyway(projectId: string) {
    this.invoke();
    this.sentAnyway.push(projectId);
    const summary = this.projects.find(p => p.Id === projectId);
    this.callbacks.onStatusChanged?.(projectId, { ...status(projectId, 'Running'), Name: summary?.Name ?? projectId, RateLimited: null });
  }
  /** Every StopProject, in order. The server pushes the project's status, Stopped, as ProjectManager does. */
  stops: string[] = [];
  async stopProject(projectId: string) {
    this.invoke();
    this.stops.push(projectId);
    const summary = this.projects.find(p => p.Id === projectId);
    this.callbacks.onStatusChanged?.(projectId, { ...status(projectId, 'Stopped'), Name: summary?.Name ?? projectId });
  }
  /** Every DeleteProject and RestoreProject, in order. A delete trashes a session that shares its folder, as the server does. */
  deletes: { projectId: string; force: boolean }[] = [];
  restores: string[] = [];
  /** When set, deleteProject or restoreProject rejects with it, as a delete script that refuses. */
  failDelete?: string;
  failRestore?: string;
  async deleteProject(projectId: string, force = false): Promise<DeleteProjectResult> {
    this.invoke();
    this.deletes.push({ projectId, force });
    if (this.failDelete) throw new Error(this.failDelete);
    return { Trashed: !!this.projects.find(p => p.Id === projectId)?.SharedFolder };
  }
  async restoreProject(projectId: string): Promise<ProjectStatus> {
    this.invoke();
    this.restores.push(projectId);
    if (this.failRestore) throw new Error(this.failRestore);
    return status(projectId, 'Stopped');
  }
  /** What listUnmanaged answers, by `{profile}/{root}`; a root not in it has none. */
  unmanaged: Record<string, UnmanagedFolder[]> = {};
  /** When set, listUnmanaged rejects with it, as a list script that fails. */
  failList?: string;
  /** Every ListUnmanaged, AdoptFolder and ForgetProject, in order. An adopt takes the folder off its root's list, as the server does. */
  listings: string[] = [];
  adopted: { profileName: string; rootName: string; path: string; actionName: string | null; inputs: Record<string, unknown> | null }[] = [];
  forgotten: string[] = [];
  async listUnmanaged(profileName: string, rootName: string): Promise<UnmanagedFolder[]> {
    this.invoke();
    this.listings.push(`${profileName}/${rootName}`);
    if (this.failList) throw new Error(this.failList);
    return this.unmanaged[`${profileName}/${rootName}`] ?? [];
  }
  async adoptFolder(profileName: string, rootName: string, path: string, actionName: string | null, inputs: Record<string, unknown> | null) {
    this.invoke();
    this.adopted.push({ profileName, rootName, path, actionName, inputs });
    const key = `${profileName}/${rootName}`;
    this.unmanaged[key] = (this.unmanaged[key] ?? []).filter(folder => folder.Path !== path);
    return { ...status(`${key}/adopted-${path}`, 'Idle'), Name: path, RootName: rootName, ProfileName: profileName, Adopted: true };
  }
  async forgetProject(projectId: string): Promise<DeleteProjectResult> {
    this.invoke();
    this.forgotten.push(projectId);
    return { Trashed: true };
  }
  async createProject(profileName: string, rootName: string, actionName: string | null, inputs: Record<string, unknown>) {
    this.invoke();
    this.created.push({ profileName, rootName, actionName, inputs });
    return this.createResult ?? { Project: status(`new${this.created.length}`, 'Running') };
  }
}

/** Lets pending promise continuations run. */
export const flush = () => new Promise<void>(resolve => setTimeout(resolve, 0));

export const project = (id: string, name: string, state: ProjectState, updatedAt: string): ProjectSummary => ({
  Id: id, Name: name, State: state, UpdatedAt: updatedAt, RootName: 'work', ProfileName: 'Default', SharedFolder: false, Adopted: false,
});
export const root: ProjectRootInfo = { Name: 'work', ProfileName: 'Default', Actions: [] } as unknown as ProjectRootInfo;
export const status = (id: string, state: ProjectState) =>
  ({ Id: id, Name: id, State: state, UpdatedAt: '2026-09-24T12:00:00Z', RootName: 'work', ProfileName: 'Default' }) as ProjectStatus;

/** Puts the hubs in the store as servers, keyed by their id, and connects each. */
export async function connectServers(hubs: Record<string, FakeHub>) {
  const conn = (id: string, hub: FakeHub): ServerConnection => ({
    serverInfo: { Id: id, Name: `Server ${id}`, Type: 'local', State: 'Running' } as ServerInfo,
    hub: hub as unknown as ServerConnection['hub'],
    connectionState: 'disconnected', projects: [], roots: [], profiles: [], usage: [],
  });
  useAppStore.setState({ serverConnections: Object.entries(hubs).map(([id, hub]) => conn(id, hub)) });
  for (const id of Object.keys(hubs)) await useAppStore.getState().connectServer(id);
}
