/**
 * Global app state using Zustand.
 * Matches Avalonia's data model: Profile → Root:Server → Projects.
 */
import { create } from 'zustand';
import { GodModeHub, type ConnectionState, type OutputMessage } from '../signalr/hub';
import type {
  AccountUsage, ProjectSummary, ProjectStatus, ClaudeMessage, PermissionDecision, PermissionDetail, AttentionItem, Importance,
} from '../signalr/types';
import * as api from '../services/hostApi';
import { FROM_LAST_COMPACTION, type AddServerRequest } from '../signalr/types';
import { projectKey, type ProjectKey } from './projectKey';
import {
  rebuildHierarchy, inProfile, SIDEBAR_GROUP_ORDER, DEFAULT_GROUP_BY,
  foldPathOf, profileFoldKey, rootFoldKey, rootFoldPrefix, profileNameOf,
  type ServerConnection, type SidebarGroupBy, type ProfileGroup,
} from './hierarchy';

export { projectKey, type ProjectKey };
/** The key of a transcript: a project's ProjectKey. */
export { projectKey as transcriptKey };
export type { ServerConnection, SidebarGroupBy, SidebarItem, RootGroup, ProfileGroup } from './hierarchy';
export {
  isListed, foldItems, descendantsOf, inProfile, profileNameOf, sameProfile, profileFoldKey, rootFoldKey, INACTIVE_FOLD_KEY,
  rootShown, rootShownOf,
} from './hierarchy';

/** The map without the keys given; the same object when it has none of them. */
/** How many of a delete script's last lines are held (#599). */
export const DELETE_PROGRESS_LINES = 20;

function without<T>(map: Record<ProjectKey, T>, keys: ReadonlySet<ProjectKey>): Record<ProjectKey, T> {
  const gone = (Object.keys(map) as ProjectKey[]).filter(k => keys.has(k));
  if (gone.length === 0) return map;
  const next = { ...map };
  for (const k of gone) delete next[k];
  return next;
}

/** A server's project list with the project in it: replaced when listed already, else appended. */
function withProject(connections: ServerConnection[], serverId: string, project: ProjectSummary): ServerConnection[] {
  return connections.map(c => c.serverInfo.Id !== serverId ? c : {
    ...c,
    projects: c.projects.some(p => p.Id === project.Id)
      ? c.projects.map(p => p.Id === project.Id ? project : p)
      : [...c.projects, project],
  });
}

function summaryOf(status: ProjectStatus): ProjectSummary {
  return {
    Id: status.Id, Name: status.Name, State: status.State,
    UpdatedAt: status.UpdatedAt, CurrentQuestion: status.CurrentQuestion,
    RootName: status.RootName, ProfileName: status.ProfileName,
    PendingPermission: status.PendingPermission, PendingQuestion: status.PendingQuestion,
    PullRequest: status.PullRequest, Kind: status.Kind,
    ActionName: status.ActionName, SharedFolder: status.SharedFolder, Adopted: status.Adopted,
    ParentId: status.ParentId, Importance: status.Importance, BackgroundTasks: status.BackgroundTasks,
    Progress: status.Progress, QuestionSeen: questionSeen(status), Hidden: status.Hidden, RateLimited: status.RateLimited,
  };
}

/** Whether the user has seen the project's question in plain text (#592), as the server's ProjectStatus.QuestionSeen says. */
const questionSeen = (s: ProjectStatus): boolean =>
  !!s.CurrentQuestion && !!s.SeenAt && Date.parse(s.QuestionAt ?? s.UpdatedAt) <= Date.parse(s.SeenAt);

// ── Transcripts (a project's output, per server) ───────────────

/**
 * Where a transcript's or a tile's lines end, and whose replay it takes (#239). `offset` is the byte
 * offset in the server's output.jsonl after the last line held, in the file's `generation` (null until
 * the server first names it): subscribing from both gets only what follows. `subscription` is the id of
 * the SubscribeProject last sent for it (null when none is): a batch or complete for any other is an
 * older subscription's, and changes nothing.
 */
export interface OutputPosition {
  offset: number;
  generation: string | null;
  subscription: string | null;
}

/**
 * A project's output as this client holds it. `phase`: 'replaying' from subscribe until its
 * subscription's OutputReplayComplete, then 'live'; 'idle' once unsubscribed, when the transcript is
 * kept to resume from.
 */
export interface Transcript extends OutputPosition {
  messages: ClaudeMessage[];
  phase: 'idle' | 'replaying' | 'live';
  /**
   * Where the lines held start in output.jsonl (#621): a transcript opens from the last compaction, and "Show earlier"
   * adds the part before it above. 0 when they start at the file's start, and while nothing is held.
   */
  start: number;
  /** How many of the messages were added above since the transcript was last filled: their keys count back from 0. */
  prepended: number;
  /** Whether a "Show earlier" read is under way. */
  loadingEarlier: boolean;
}

const emptyTranscript: Transcript = {
  messages: [], offset: 0, generation: null, subscription: null, phase: 'idle', start: 0, prepended: 0, loadingEarlier: false,
};

/** The ids this page gives its subscriptions: unique on the page, which is all a connection needs. */
let subscriptions = 0;
const newSubscription = () => `s${++subscriptions}`;

/** Whether a batch or complete answers the subscription a transcript or tile holds now, and so is for it. */
const answers = (p: OutputPosition, subscription: string) => p.subscription === subscription;

/** An attention item and the server it is from: attention is per server, merged here. */
export interface ServerAttentionItem extends AttentionItem {
  serverId: string;
}

/**
 * Replaces one server's items in the merged list, keeping it oldest first and one item per
 * ProjectKey (the last a server lists, should it list a project twice). Oldest by time, not by text:
 * the server writes no trailing zeros in fractional seconds, so `…:00.5Z` is later than `…:00.52Z` as text.
 * A page locked to a profile (#340) keeps only that profile's: its inbox, and the count in its title.
 */
function mergeAttention(all: ServerAttentionItem[], serverId: string, items: AttentionItem[], locked: string | null): ServerAttentionItem[] {
  const fresh = new Map(items.filter(i => inProfile(i.Profile, locked ?? 'All')).map(i => [i.ProjectId, { ...i, serverId }]));
  return [...all.filter(i => i.serverId !== serverId), ...fresh.values()]
    .sort((a, b) => (Date.parse(a.Since) - Date.parse(b.Since))
      || projectKey(a.serverId, a.ProjectId).localeCompare(projectKey(b.serverId, b.ProjectId)));
}

/** What is typed in an inbox item and not sent yet. */
export interface InboxDraft {
  reply: string;
  /** The reason to deny with, and the permission request it was typed for: it is that request's alone (#218). */
  deny: { requestId: string; message: string } | null;
}

/** How many turns a tile asks for (tail mode: subscribe from -N). */
export const TILE_TAIL_TURNS = 2;

/** What a replayed batch or complete says of itself: the subscription it answers, and the file's generation. */
interface ReplayOf {
  subscription: string;
  generation: string;
}

/**
 * Appends the lines past the transcript's offset, so a line received twice is kept once. A batch
 * from offset 0, or in another generation, is the whole file, so what was held is dropped first; a
 * batch that starts past the offset would leave a gap, and is not applied, unless nothing is held:
 * a replay from the last compaction (#621) starts where that is, and so do the lines held.
 */
function appendLines(t: Transcript, lines: OutputMessage[], batch?: ReplayOf & { fromOffset: number }): { transcript: Transcript; fresh: OutputMessage[] } {
  const base = batch && (batch.fromOffset === 0 || batch.generation !== t.generation)
    ? { ...t, messages: [], offset: 0, start: 0, prepended: 0, generation: batch.generation }
    : t;
  const holdsNothing = base.offset === 0 && base.messages.length === 0;
  if (batch && batch.fromOffset > base.offset && !holdsNothing) return { transcript: t, fresh: [] };
  const from = batch && holdsNothing ? batch.fromOffset : base.offset;
  const fresh = lines.filter(l => l.offset > from);
  if (fresh.length === 0) return { transcript: base, fresh };
  const added = fresh.map(l => l.message);
  return {
    transcript: { ...base, messages: [...base.messages, ...added], offset: fresh[fresh.length - 1].offset, start: holdsNothing ? from : base.start },
    fresh,
  };
}

// ── Pending sends (#383) ───────────────────────────────────────

/**
 * A message this client sent that claude has not echoed yet (--replay-user-messages): shown at once,
 * dimmed, until the echo takes its place. Transient: kept in this page only, never persisted or shared.
 */
export interface PendingSend {
  id: string;
  text: string;
  /** Where the transcript ended when it was sent: only a line after it can be its echo. */
  offset: number;
  generation: string | null;
  /** The session stopped or failed before claude took it. */
  notTaken: boolean;
}

let pendingIds = 0;

/** The text of a message the user typed, as claude echoes it; null for any other line (a tool result, a command's output). */
function typedText(m: ClaudeMessage): string | null {
  if (m.type !== 'user' || m.commandNote || m.contentItems.length === 0 || m.contentItems.some(c => c.type !== 'text')) return null;
  return m.contentItems.map(c => c.text ?? '').join('');
}

/**
 * The pending sends the lines leave: each echo takes the oldest one with its text sent before it,
 * so the same text sent twice is matched in order. A slash command is echoed as what it does, not as
 * its text: the end of the turn after it (its result, or the marker it puts in) takes it.
 */
function unechoed(pending: PendingSend[], lines: OutputMessage[], generation: string | null): PendingSend[] {
  let left = pending;
  for (const { offset, message } of lines) {
    const after = (p: PendingSend) => p.generation !== generation || offset > p.offset;
    const text = typedText(message)?.trim();
    if (text !== undefined) {
      const i = left.findIndex(p => after(p) && p.text.trim() === text);
      if (i >= 0) left = left.filter((_, j) => j !== i);
    } else if (message.type === 'result' || message.marker) {
      left = left.filter(p => !(after(p) && p.text.trimStart().startsWith('/')));
    }
  }
  return left;
}

/** The project's pending sends replaced: none drops its entry. */
function withPending(all: Record<ProjectKey, PendingSend[]>, key: ProjectKey, pending: PendingSend[]): Record<ProjectKey, PendingSend[]> {
  if (pending === (all[key] ?? [])) return all;
  const next = { ...all };
  if (pending.length > 0) next[key] = pending;
  else delete next[key];
  return next;
}

// ── Active page (replaces modal booleans) ─────────────────────
export type ActivePage =
  | { type: 'appSettings' }
  | { type: 'addServer' }
  | { type: 'editServer'; serverId: string }
  | { type: 'createProject'; context?: { serverId: string; profileName: string; rootName: string } };

// ── Store interface ────────────────────────────────────────────

interface AppState {
  // Mobile detection
  isMobile: boolean;
  setIsMobile: (mobile: boolean) => void;
  // Raw server connections
  serverConnections: ServerConnection[];
  getConnection: (serverId: string) => ServerConnection | undefined;
  getHub: (serverId: string) => GodModeHub | undefined;

  // Computed hierarchy (rebuilt from serverConnections)
  profileGroups: ProfileGroup[];
  inactiveServers: ServerConnection[];
  profileFilterOptions: string[];
  profileFilter: string;
  /** Does nothing in a locked page, whose filter is its profile. */
  setProfileFilter: (filter: string) => void;

  // The window this page is in (#340): the app's main window, unlocked, or a profile's own, locked to it
  /** The profile this page's window is locked to, by name across every server; null in the main window. */
  lockedProfile: string | null;
  /** Whether the app can open a profile in a window of its own (Windows). */
  canOpenWindows: boolean;
  /** Asks the app which window this page is in, and locks the page when it is a profile's. */
  loadWindow: () => Promise<void>;
  /** Opens the profile in its own window, or brings forward the one it has. */
  openProfileWindow: (profile: string) => Promise<void>;

  // Sidebar grouping
  sidebarGroupBy: SidebarGroupBy;
  cycleSidebarGroupBy: () => void;
  /** The parents whose rows are collapsed in the list, hiding what they started (#390); kept on this device. */
  collapsedSessions: Record<ProjectKey, true>;
  toggleCollapsed: (key: ProjectKey) => void;
  /**
   * The profile and root headers, and the inactive servers' section, folded in the list (#427); kept on this
   * device, by the keys hierarchy.ts gives them (`profileFoldKey`, `rootFoldKey`, `INACTIVE_FOLD_KEY`).
   */
  foldedHeaders: Record<string, true>;
  toggleFoldedHeader: (key: string) => void;

  // Server lifecycle
  loadServers: () => Promise<void>;
  addServer: (req: AddServerRequest) => Promise<void>;
  removeServer: (serverId: string) => Promise<void>;
  connectServer: (serverId: string) => Promise<void>;
  disconnectServer: (serverId: string) => Promise<void>;
  startServer: (serverId: string) => Promise<void>;
  /**
   * The server's lists again, and what is held reconciled with them (#239): a project gone gets what a
   * ProjectDeleted would.
   */
  refreshProjects: (serverId: string) => Promise<void>;
  /**
   * By server: its project list is the one it gave on this connection. Until it is, a project missing
   * from it may be there, so no view says it is not found.
   */
  projectsListed: Record<string, true>;
  /** Retries every server that is not connected, now: the page woke, or the network is back. */
  retryServers: () => void;

  // Selected project (by serverId + projectId)
  selectedProject: { serverId: string; projectId: string } | null;
  selectProject: (serverId: string, projectId: string) => void;
  clearSelection: () => void;
  /**
   * Lists and opens a project this client created, from its own createProject result. The
   * ProjectCreated broadcast goes to every client and only lists it, so nobody else's view moves.
   */
  openCreatedProject: (serverId: string, status: ProjectStatus) => void;

  // Project output: transcripts by ProjectKey; outputMessages is the selected one's.
  // The store owns subscriptions: a component opens and closes one, and the store (re)subscribes each
  // open one whenever its server connects, from its own offset (#171)
  transcripts: Record<ProjectKey, Transcript>;
  /**
   * Opens a project's output, resuming from the offset of the transcript held, or, holding none, from the last
   * compaction (#621). Resolves after the replay; while not connected, at once, and the store subscribes when the
   * server connects.
   */
  subscribeOutput: (serverId: string, projectId: string) => Promise<void>;
  /**
   * "Show earlier" (#621): adds the part of the output before the transcript's lines above them, back to the
   * compaction before it or the file's start. One part per call; nothing while one is loading, or at the start.
   */
  showEarlierOutput: (serverId: string, projectId: string) => Promise<void>;
  /** Stops a project's live output. The transcript is kept, to resume from. */
  unsubscribeOutput: (serverId: string, projectId: string) => Promise<void>;
  /** Opens a tile on the last `turns` turns of a project's output (tileMessages, not a transcript). */
  subscribeTail: (serverId: string, projectId: string, turns: number) => Promise<void>;
  /** Closes a tile. */
  unsubscribeTail: (serverId: string, projectId: string) => Promise<void>;
  outputMessages: ClaudeMessage[];

  // Permission prompts and AskUserQuestion (ProjectSummary.PendingPermission / PendingQuestion). These, markSeen
  // and replyAndResume reject, saying so, when the server has left the list: the caller keeps what was typed
  respondToPermission: (serverId: string, projectId: string, requestId: string, decision: PermissionDecision) => Promise<void>;
  /** What a pending permission request would run, fetched when its card shows: pushes carry only its summary (#234). */
  getPermissionDetail: (serverId: string, projectId: string, requestId: string) => Promise<PermissionDetail>;
  answerQuestion: (serverId: string, projectId: string, requestId: string, answers: Record<string, string>) => Promise<void>;

  // What needs the user, across every connected server, oldest first. Key an item by projectKey(serverId, ProjectId)
  attention: ServerAttentionItem[];
  /** What the phone's home screen shows: the inbox (the default), or the project list. A wide screen shows both. */
  homeView: 'inbox' | 'projects';
  setHomeView: (view: 'inbox' | 'projects') => void;
  /** The inbox item a notification tap opened, and when (Date.now()): a new object for each tap, even on the same item. */
  inboxFocus: { key: ProjectKey; at: number } | null;
  /** Shows the inbox on one item: a tapped notification. */
  openInboxItem: (serverId: string, projectId: string) => void;
  markSeen: (serverId: string, projectId: string) => Promise<void>;
  /** The user opened the project, in a window in front (#592): the server settles its item by kind. */
  markOpened: (serverId: string, projectId: string) => Promise<void>;
  /** Sets how much the project may interrupt the user (#438); its StatusChanged and AttentionChanged bring it back. */
  setImportance: (serverId: string, projectId: string, importance: Importance) => Promise<void>;
  /** Hides the project from the list, or shows it again (#598); its StatusChanged brings it back. */
  setHidden: (serverId: string, projectId: string, hidden: boolean) => Promise<void>;
  /** Answers a project whether its claude runs or not (resuming it if needed). */
  replyAndResume: (serverId: string, projectId: string, text: string) => Promise<void>;
  /**
   * The project's view's messages, by ProjectKey, until claude echoes them (#383): each shows at once, pending.
   * Only this page's, and gone with a reload.
   */
  pendingSends: Record<ProjectKey, PendingSend[]>;
  /** Sends as replyAndResume does, the message pending in the conversation meanwhile; a send that fails takes it away. */
  sendReply: (serverId: string, projectId: string, text: string) => Promise<void>;
  /**
   * The inbox items' unsent text, by ProjectKey: held here rather than in the item, so it survives the
   * item remounting (the phone's home left and come back to, the pane collapsed, a rotation) (#240).
   */
  inboxDrafts: Record<ProjectKey, InboxDraft>;
  setInboxDraft: (serverId: string, projectId: string, draft: Partial<InboxDraft>) => void;
  /**
   * The project view's unsent text, by ProjectKey (#581): it outlives the view, so opening another session and
   * coming back finds it. Only while the app runs; sending, deleting or forgetting the session clears it.
   */
  composerDrafts: Record<ProjectKey, string>;
  setComposerDraft: (serverId: string, projectId: string, text: string) => void;
  /**
   * The delete script's lines (its CreationProgress), by ProjectKey, for a session being deleted (#599), the last
   * {@link DELETE_PROGRESS_LINES} of them: until it leaves the list, or its delete fails and it is no longer Deleting.
   */
  deleteProgress: Record<ProjectKey, string[]>;

  // Tile view
  isTileView: boolean;
  setTileView: (tile: boolean) => void;
  // By ProjectKey
  tileMessages: Record<ProjectKey, ClaudeMessage[]>;
  tileLoading: Record<ProjectKey, boolean>;
  /** The open tiles, each with the offset after its last line (-turns until it has one), which it resumes from. */
  tiles: Record<ProjectKey, OutputPosition>;
  setTileLoading: (key: ProjectKey, loading: boolean) => void;
  clearTileMessages: () => void;

  // UI pages (replaces modals)
  activePage: ActivePage | null;
  setActivePage: (page: ActivePage | null) => void;
  closePage: () => void;

  // Feature visibility
  featureProfiles: boolean;
  setFeatureFlag: (flag: 'featureProfiles', value: boolean) => void;
}

// ── Store ──────────────────────────────────────────────────────

/**
 * What is held for projects their server no longer has, dropped, whether it said so (ProjectDeleted)
 * or a list after a reconnect shows it: drafts, tiles and output. A transcript still open
 * stays open, empty and unsubscribed, so it is subscribed afresh should its project come back (created
 * again with the same ID). The selection stays, and its view says the project is not found.
 * The caller works out what depends on the lists.
 */
function forgotten(state: AppState, keys: ReadonlySet<ProjectKey>): Partial<AppState> {
  if (keys.size === 0) return {};
  const transcripts: Record<ProjectKey, Transcript> = {};
  for (const [key, t] of Object.entries(state.transcripts) as [ProjectKey, Transcript][]) {
    if (!keys.has(key)) transcripts[key] = t;
    else if (t.phase !== 'idle') transcripts[key] = { ...emptyTranscript, phase: 'replaying' };
  }
  const collapsedSessions = without(state.collapsedSessions, keys);
  if (collapsedSessions !== state.collapsedSessions) saveKeySet(COLLAPSED_KEY, collapsedSessions);
  const sel = state.selectedProject;
  return {
    transcripts, collapsedSessions, inboxDrafts: without(state.inboxDrafts, keys),
    composerDrafts: without(state.composerDrafts, keys),
    deleteProgress: without(state.deleteProgress, keys),
    pendingSends: without(state.pendingSends, keys),
    tiles: without(state.tiles, keys), tileMessages: without(state.tileMessages, keys), tileLoading: without(state.tileLoading, keys),
    ...(sel && keys.has(projectKey(sel.serverId, sel.projectId)) ? { outputMessages: [] } : {}),
  };
}

/** The server's keys, held anywhere in the store, whose project is not in its list. */
function goneKeys(state: AppState, serverId: string, projects: ProjectSummary[]): Set<ProjectKey> {
  const prefix = projectKey(serverId, '');
  const kept = new Set(projects.map(p => projectKey(serverId, p.Id)));
  const sel = state.selectedProject;
  const held = [
    state.transcripts, state.inboxDrafts, state.composerDrafts, state.tiles, state.collapsedSessions,
  ].flatMap(map => Object.keys(map) as ProjectKey[]);
  if (sel) held.push(projectKey(sel.serverId, sel.projectId));
  return new Set(held.filter(k => k.startsWith(prefix) && !kept.has(k)));
}

/**
 * Whether a project waits on the user's answer (WAIT), as its server's status says (#441): an AskUserQuestion, until it
 * is answered, or a question in plain text it ended its turn on, or was stopped on, until the user has seen it (#592:
 * it may still hold it for a reply, but waits on the user no more). Never from its live output: the server decides at
 * the turn's end, from the turn's final text, and a turn's narration ending in '?' is no question.
 */
export const waitsOnUser = (p: ProjectSummary) =>
  !!p.PendingQuestion || (p.State === 'WaitingInput' || p.State === 'Stopped' && !!p.CurrentQuestion) && !p.QuestionSeen;

/** A project added to its server's list (replacing it if listed already), and what is derived from the lists. */
function listed(state: AppState, serverId: string, project: ProjectSummary): Partial<AppState> {
  const connections = withProject(state.serverConnections, serverId, project);
  const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(connections, state.profileFilter, state.sidebarGroupBy);
  return { serverConnections: connections, profileGroups, inactiveServers, profileFilterOptions };
}

/**
 * The folds that hide the session's row opened, from its profile down (#427, #397): it was selected from the
 * inbox, a notification or voice, so it is shown. Nothing when none hides it.
 */
function revealed(state: AppState, key: ProjectKey): Partial<AppState> {
  const path = foldPathOf(state.profileGroups, key);
  if (!path) return {};
  const updates: Partial<AppState> = {};
  const foldedHeaders = pruned(state.foldedHeaders, k => path.headers.includes(k));
  if (foldedHeaders !== state.foldedHeaders) { saveKeySet(FOLDED_HEADERS_KEY, foldedHeaders); updates.foldedHeaders = foldedHeaders; }
  const collapsedSessions = pruned(state.collapsedSessions, k => path.sessions.includes(k));
  if (collapsedSessions !== state.collapsedSessions) { saveKeySet(COLLAPSED_KEY, collapsedSessions); updates.collapsedSessions = collapsedSessions; }
  return updates;
}

// Helper to persist sidebar groupBy
const GROUPBY_KEY = 'godmode-sidebar-groupby';
/** The stored group-by, else the default: a stored value that is no longer a mode (`profile`, before #308) included. */
export function loadGroupBy(): SidebarGroupBy {
  const v = localStorage.getItem(GROUPBY_KEY);
  return SIDEBAR_GROUP_ORDER.includes(v as SidebarGroupBy) ? v as SidebarGroupBy : DEFAULT_GROUP_BY;
}

const COLLAPSED_KEY = 'godmode-collapsed-sessions';
const FOLDED_HEADERS_KEY = 'godmode-folded-headers';

/**
 * The set of keys this device keeps under `storageKey`, else none: what is not an object of `true`s (`"null"`,
 * an array, a value of another kind) is read as none, and an entry that is not `true` is dropped (#397).
 */
export function loadKeySet<K extends string>(storageKey: string): Record<K, true> {
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(storageKey) || '{}');
    if (typeof stored !== 'object' || stored === null || Array.isArray(stored)) return {} as Record<K, true>;
    return Object.fromEntries(Object.entries(stored).filter(([, v]) => v === true)) as Record<K, true>;
  } catch {
    return {} as Record<K, true>;
  }
}
function saveKeySet(storageKey: string, set: Record<string, true>) {
  try { localStorage.setItem(storageKey, JSON.stringify(set)); } catch { /* kept for this page only */ }
}
/** The set with the key in it or out of it. */
function toggled<K extends string>(set: Record<K, true>, key: K): Record<K, true> {
  const next = { ...set };
  if (next[key]) delete next[key]; else next[key] = true;
  return next;
}
/** The set without the keys `drop` names; the same object when it has none of them. */
function pruned<K extends string>(set: Record<K, true>, drop: (key: K) => boolean): Record<K, true> {
  const keys = Object.keys(set) as K[];
  if (!keys.some(drop)) return set;
  return Object.fromEntries(keys.filter(k => !drop(k)).map(k => [k, true])) as Record<K, true>;
}

/**
 * The folded headers without those of what the server no longer lists: its roots, once it has given them on
 * this connection; and a profile, only once every server has given its lists and none has it, as a server not
 * connected may still have it.
 */
function prunedHeaders(state: AppState, serverId: string, connections: ServerConnection[]): Record<string, true> {
  const prefix = rootFoldPrefix(serverId);
  const conn = connections.find(c => c.serverInfo.Id === serverId)!;
  const roots = new Set(conn.roots.map(r => rootFoldKey(serverId, profileNameOf(r.ProfileName), r.Name)));
  const listedAll = connections.every(c => c.serverInfo.Id === serverId || state.projectsListed[c.serverInfo.Id]);
  const profiles = new Set(connections.flatMap(c => [
    ...c.profiles.map(p => p.Name), ...c.roots.map(r => profileNameOf(r.ProfileName)),
    ...c.projects.map(p => profileNameOf(p.ProfileName)),
  ]).map(profileFoldKey));
  const folded = pruned(state.foldedHeaders, key =>
    (key.startsWith(prefix) && !roots.has(key)) || (listedAll && key.startsWith('profile:') && !profiles.has(key)));
  if (folded !== state.foldedHeaders) saveKeySet(FOLDED_HEADERS_KEY, folded);
  return folded;
}

/** What a call to a server that is not connected says: a server offline, reconnecting or not. */
export function offlineMessage(conn: ServerConnection): string {
  return conn.connectionState === 'disconnected'
    ? `Server offline: ${conn.serverInfo.Name} is not connected`
    : `Server offline: ${conn.serverInfo.Name} is reconnecting. Try again once it is back`;
}

// Retry each server that is not connected when the page is shown again, or the network is back
let watchingWake = false;
function watchWake(retry: () => void) {
  if (watchingWake || typeof document === 'undefined') return;
  watchingWake = true;
  document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') retry(); });
  window.addEventListener('online', retry);
}

export const useAppStore = create<AppState>((set, get) => {
  /** The server's accounts' usage readings (#600), its whole list: its roots and profiles show them, and nothing else changes. */
  const setUsage = (serverId: string, usage: AccountUsage[]) => set(state => ({
    serverConnections: state.serverConnections.map(c => c.serverInfo.Id === serverId ? { ...c, usage } : c),
  }));

  /**
   * Opens a tile on a project's output from fromOffset: -turns for a new tail, which starts empty, or
   * the tile's offset to resume, adding what follows. Subscribed when its server connects.
   */
  const openTail = async (serverId: string, projectId: string, fromOffset: number) => {
    const conn = get().getConnection(serverId);
    if (!conn) return;
    const key = projectKey(serverId, projectId);
    const connected = conn.connectionState === 'connected';
    // A new tail holds nothing yet, so no generation; a resume holds its lines, in theirs
    const tile: OutputPosition = {
      offset: fromOffset,
      generation: fromOffset < 0 ? null : get().tiles[key]?.generation ?? null,
      subscription: connected ? newSubscription() : null,
    };
    set(state => ({
      tileMessages: fromOffset < 0 ? { ...state.tileMessages, [key]: [] } : state.tileMessages,
      tileLoading: { ...state.tileLoading, [key]: true },
      tiles: { ...state.tiles, [key]: tile },
    }));
    if (!tile.subscription) return;
    await conn.hub.subscribeProject(projectId, fromOffset, tile.subscription, tile.generation);
  };

  /**
   * The server's hub for a call the user makes. Rejects, saying why, when the server has left the
   * list, or is not connected: SignalR's own message says only that the connection is not Connected.
   */
  const hubFor = (serverId: string): GodModeHub => {
    const conn = get().getConnection(serverId);
    if (!conn) throw new Error("This project's server is no longer in the server list");
    if (conn.connectionState !== 'connected') throw new Error(offlineMessage(conn));
    return conn.hub;
  };

  /** Ends a subscription on the server. A lost connection has none to end: its server dropped them. */
  const unsubscribe = async (serverId: string, projectId: string) => {
    const conn = get().getConnection(serverId);
    if (conn?.connectionState === 'connected') await conn.hub.unsubscribeProject(projectId);
  };

  return {
  // Mobile detection
  isMobile: false,
  setIsMobile: (mobile) => set({ isMobile: mobile }),

  serverConnections: [],
  profileGroups: [],
  inactiveServers: [],
  profileFilterOptions: ['All'],
  profileFilter: 'All',

  getConnection: (serverId) => get().serverConnections.find(c => c.serverInfo.Id === serverId),
  getHub: (serverId) => get().serverConnections.find(c => c.serverInfo.Id === serverId)?.hub,

  setProfileFilter: (filter) => {
    if (get().lockedProfile !== null) return;
    const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(get().serverConnections, filter, get().sidebarGroupBy);
    set({ profileFilter: filter, profileGroups, inactiveServers, profileFilterOptions });
  },

  // Sidebar grouping
  sidebarGroupBy: loadGroupBy(),
  cycleSidebarGroupBy: () => {
    const current = get().sidebarGroupBy;
    const idx = SIDEBAR_GROUP_ORDER.indexOf(current);
    const next = SIDEBAR_GROUP_ORDER[(idx + 1) % SIDEBAR_GROUP_ORDER.length];
    localStorage.setItem(GROUPBY_KEY, next);
    const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(get().serverConnections, get().profileFilter, next);
    set({ sidebarGroupBy: next, profileGroups, inactiveServers, profileFilterOptions });
  },
  collapsedSessions: loadKeySet<ProjectKey>(COLLAPSED_KEY),
  toggleCollapsed: (key) => {
    const collapsedSessions = toggled(get().collapsedSessions, key);
    saveKeySet(COLLAPSED_KEY, collapsedSessions);
    set({ collapsedSessions });
  },
  foldedHeaders: loadKeySet(FOLDED_HEADERS_KEY),
  toggleFoldedHeader: (key) => {
    const foldedHeaders = toggled(get().foldedHeaders, key);
    saveKeySet(FOLDED_HEADERS_KEY, foldedHeaders);
    set({ foldedHeaders });
  },

  lockedProfile: null,
  canOpenWindows: false,
  loadWindow: async () => {
    const { Profile, CanOpenWindows } = await api.windowInfo();
    set(state => {
      const lockedProfile = Profile ?? null;
      if (lockedProfile === null) return { canOpenWindows: CanOpenWindows };
      return {
        lockedProfile, canOpenWindows: CanOpenWindows, profileFilter: lockedProfile,
        ...rebuildHierarchy(state.serverConnections, lockedProfile, state.sidebarGroupBy),
        attention: state.attention.filter(i => inProfile(i.Profile, lockedProfile)),
      };
    });
  },
  openProfileWindow: (profile) => api.openProfileWindow(profile),

  // ── Server lifecycle ──────────────────────────────────────

  loadServers: async () => {
    console.info('[store] loadServers: waiting for host API');
    watchWake(() => get().retryServers());
    // Which window this page is in, before any server's list: a locked page never shows another profile's
    await Promise.all([api.waitUntilReady(), get().loadWindow()]);
    try {
      const servers = await api.fetchServers();
      console.info(`[store] loadServers: fetched ${servers.length} servers:`, servers.map(s => `${s.Name}(${s.State})`));
      const existing = get().serverConnections;

      // Preserve hubs and connection state for servers that are still present
      const connections: ServerConnection[] = servers.map(s => {
        const prev = existing.find(c => c.serverInfo.Id === s.Id);
        if (prev) {
          return { ...prev, serverInfo: s };
        }
        return {
          serverInfo: s,
          hub: new GodModeHub(),
          connectionState: 'disconnected' as ConnectionState,
          projects: [],
          roots: [],
          profiles: [],
          usage: [],
        };
      });

      // A server that left the list (removed here, or in another client) stops retrying: its hub goes with it
      for (const gone of existing.filter(c => !connections.some(n => n.serverInfo.Id === c.serverInfo.Id))) {
        console.info(`[store] loadServers: ${gone.serverInfo.Name} left the list, disconnecting`);
        gone.hub.disconnect().catch(err => console.warn('[store] disconnect failed:', gone.serverInfo.Id, err));
      }

      const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(connections, get().profileFilter, get().sidebarGroupBy);
      console.info(`[store] loadServers: ${profileGroups.length} profiles, ${inactiveServers.length} inactive`);
      // A server that left the list takes its inbox items with it: nothing could answer them
      set(state => {
        const attention = state.attention.filter(i => connections.some(c => c.serverInfo.Id === i.serverId));
        return {
          serverConnections: connections, profileGroups, inactiveServers, profileFilterOptions,
          attention: attention.length === state.attention.length ? state.attention : attention,
        };
      });

      // Subscribe to SSE events (once)
      if (existing.length === 0) {
        console.info('[store] loadServers: subscribing to events');
        api.subscribeEvents((type) => {
          if (type === 'serversChanged') {
            console.info('[store] SSE: serversChanged');
            get().loadServers();
          }
        });
      }

      // Auto-connect to servers that aren't already connected
      // Skip codespaces that are clearly stopped (they'd need starting first)
      for (const conn of connections) {
        if (conn.connectionState !== 'disconnected') continue;
        if (conn.serverInfo.Type === 'github' && conn.serverInfo.State === 'Stopped') continue;
        console.info(`[store] Auto-connecting to ${conn.serverInfo.Name} (${conn.serverInfo.Id})`);
        get().connectServer(conn.serverInfo.Id).catch(err =>
          console.warn(`[store] Auto-connect to ${conn.serverInfo.Name} failed:`, err)
        );
      }
    } catch (err) {
      console.error('[store] Failed to load servers:', err);
    }
  },

  addServer: async (req) => {
    await api.addServer(req);
    await get().loadServers();
    set({ activePage: null });
  },

  removeServer: async (serverId) => {
    const conn = get().getConnection(serverId);
    if (conn) conn.hub.disconnect();
    try {
      await api.removeServer(serverId);
    } catch (err) {
      console.error('Failed to remove server:', err);
    }
    await get().loadServers();
    set({ activePage: null });
  },

  startServer: async (serverId) => {
    try {
      await api.startServer(serverId);
      // SSE will push serversChanged events as the server transitions states
    } catch (err) {
      console.error('Failed to start server:', err);
    }
  },

  connectServer: async (serverId) => {
    console.info(`[store] connectServer: ${serverId}`);
    const state = get();
    const conn = state.serverConnections.find(c => c.serverInfo.Id === serverId);
    if (!conn) { console.warn(`[store] connectServer: no connection found for ${serverId}`); return; }

    const updateConn = (updates: Partial<ServerConnection>) => {
      set(state => {
        const connections = state.serverConnections.map(c =>
          c.serverInfo.Id === serverId ? { ...c, ...updates } : c
        );
        const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(connections, state.profileFilter, state.sidebarGroupBy);
        return { serverConnections: connections, profileGroups, inactiveServers, profileFilterOptions };
      });
    };

    /**
     * Output lines for a project: a replayed batch, taken only by the transcript or tile whose
     * subscription it answers, or one live line, taken by those whose replay is complete.
     */
    const receiveOutput = (projectId: string, lines: OutputMessage[], batch?: ReplayOf & { fromOffset: number }) => {
      const key = projectKey(serverId, projectId);
      set(state => {
        const updates: Partial<AppState> = {};

        const held = state.transcripts[key];
        if (held && (batch ? answers(held, batch.subscription) : held.phase === 'live')) {
          const { transcript, fresh } = appendLines(held, lines, batch);
          updates.transcripts = { ...state.transcripts, [key]: transcript };
          const pending = state.pendingSends[key];
          if (pending && fresh.length > 0) {
            updates.pendingSends = withPending(state.pendingSends, key, unechoed(pending, fresh, transcript.generation));
          }
          const sel = state.selectedProject;
          if (sel?.serverId === serverId && sel.projectId === projectId) {
            updates.outputMessages = transcript.messages;
          }
        }

        // An open tile takes its own subscription's replay while loading, then live lines: those past its
        // offset. A batch in another generation than the tile's lines replaces them: the server replayed from 0
        const tile = state.tiles[key];
        const loading = !!state.tileLoading[key];
        if (state.isTileView && tile && (batch ? loading && answers(tile, batch.subscription) : !loading)) {
          const restart = batch !== undefined && batch.generation !== tile.generation;
          const offset = restart ? 0 : tile.offset;
          const fresh = lines.filter(l => l.offset > offset);
          if (fresh.length > 0 || restart) {
            const kept = restart ? [] : state.tileMessages[key] ?? [];
            updates.tileMessages = { ...state.tileMessages, [key]: [...kept, ...fresh.map(l => l.message)] };
            updates.tiles = { ...state.tiles, [key]: {
              ...tile, offset: fresh.length > 0 ? fresh[fresh.length - 1].offset : offset, generation: batch?.generation ?? tile.generation,
            } };
          }
        }
        return updates;
      });
    };

    /** A project deleted on this server: drop it and what is held for it (the selection stays, and shows it is gone). */
    const removeProject = (projectId: string) => {
      set(state => {
        const connections = state.serverConnections.map(c =>
          c.serverInfo.Id === serverId
            ? { ...c, projects: c.projects.filter(p => p.Id !== projectId) }
            : c
        );
        const updates = forgotten(state, new Set([projectKey(serverId, projectId)]));
        const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(connections, state.profileFilter, state.sidebarGroupBy);
        return { serverConnections: connections, profileGroups, inactiveServers, profileFilterOptions, ...updates };
      });
    };

    /**
     * A project created on this server is listed. One whose transcript is still open, empty, from a
     * project that had its ID (deleted, then created again) is subscribed afresh.
     */
    const addProject = (project: ProjectSummary) => {
      set(state => listed(state, serverId, project));
      const held = get().transcripts[projectKey(serverId, project.Id)];
      if (held && held.phase !== 'idle' && held.subscription === null && get().getConnection(serverId)?.connectionState === 'connected') {
        get().subscribeOutput(serverId, project.Id).catch(err => console.error('[store] subscribe failed:', serverId, err));
      }
    };

    /**
     * On each connect, the first or after a lost connection: the lists again, and every open
     * transcript and tile subscribed from its offset, as a new connection holds no subscriptions.
     * The one place that resubscribes; components only open and close (#171). What was open when the
     * connection came was subscribed on the lost one, or not yet; what opens from then on subscribes
     * on this one itself (a tile the new list adds, say), so is left alone (#239).
     */
    const catchUp = async () => {
      const prefix = projectKey(serverId, '');
      const openThen = <T extends OutputPosition>(map: Record<ProjectKey, T>, open: (p: T) => boolean) =>
        new Map((Object.entries(map) as [ProjectKey, T][])
          .filter(([key, p]) => key.startsWith(prefix) && open(p)).map(([key, p]) => [key, p.subscription]));
      const transcriptsThen = openThen(get().transcripts, t => t.phase !== 'idle');
      const tilesThen = openThen(get().tiles, () => true);
      /** Still open, on the subscription it had when the connection came. */
      const unchanged = (then: Map<ProjectKey, string | null>, key: ProjectKey, now: OutputPosition | undefined) =>
        now !== undefined && then.has(key) && then.get(key) === now.subscription;

      await get().refreshProjects(serverId);
      // Of the projects listed now: one deleted meanwhile is not subscribed
      const state = get();
      const projects = state.getConnection(serverId)?.projects ?? [];
      const keyed = projects.map(p => ({ projectId: p.Id, key: projectKey(serverId, p.Id) }));
      const isOpen = (key: ProjectKey) => state.transcripts[key] !== undefined && state.transcripts[key].phase !== 'idle';
      const transcripts = keyed.filter(({ key }) => isOpen(key) && unchanged(transcriptsThen, key, state.transcripts[key]));
      // One subscription per project: a transcript open on it wins over a tile
      const tiles = keyed.filter(({ key }) => !isOpen(key) && unchanged(tilesThen, key, state.tiles[key]));
      await Promise.all([
        ...transcripts.map(({ projectId }) => get().subscribeOutput(serverId, projectId)),
        ...tiles.map(({ projectId, key }) => openTail(serverId, projectId, state.tiles[key].offset)),
      ].map(p => p.catch(err => console.error('[store] resubscribe failed:', serverId, err))));
    };
    let caughtUp: Promise<void> = Promise.resolve();

    conn.hub.setCallbacks({
      onStateChanged: (connectionState) => {
        updateConn({ connectionState });
        // The list held is from a connection before this one, until the catch-up takes it again
        if (connectionState !== 'connected' && get().projectsListed[serverId]) {
          set(state => {
            const projectsListed = { ...state.projectsListed };
            delete projectsListed[serverId];
            return { projectsListed };
          });
        }
        if (connectionState === 'connected') caughtUp = catchUp();
        if (connectionState === 'connected') {
          // A reconnect may have missed pushes: take the whole list again
          conn.hub.getAttention()
            .then(items => set(state => ({ attention: mergeAttention(state.attention, serverId, items, state.lockedProfile) })))
            .catch(err => console.error('[store] getAttention failed:', serverId, err));
        } else if (connectionState === 'disconnected') {
          set(state => ({ attention: mergeAttention(state.attention, serverId, [], state.lockedProfile) }));
        }
      },
      onAttentionChanged: (items) => set(state => ({ attention: mergeAttention(state.attention, serverId, items, state.lockedProfile) })),
      // Every client hears of every created project: list it, and leave the view alone (#170)
      onProjectCreated: (status) => addProject(summaryOf(status)),
      onProjectDeleted: removeProject,
      // A root added, edited or removed on the host: the server's whole lists. Its sessions that come
      // or go are pushed as ProjectCreated and ProjectDeleted
      onRootsChanged: (roots, profiles) => set(state => {
        const connections = state.serverConnections.map(c =>
          c.serverInfo.Id === serverId ? { ...c, roots, profiles } : c
        );
        return { serverConnections: connections, ...rebuildHierarchy(connections, state.profileFilter, state.sidebarGroupBy) };
      }),
      // An account's reading changed (#600): the server's whole list, for its roots' and profiles' bars
      onUsageChanged: (usage) => setUsage(serverId, usage),
      onStatusChanged: (_projectId, status) => {
        set(state => {
          // Stopped or failed with a message not echoed: claude never took it, and the message says so
          const key = projectKey(serverId, status.Id);
          const before = state.getConnection(serverId)?.projects.find(p => p.Id === status.Id)?.State;
          const pending = state.pendingSends[key];
          const notTaken = pending && before !== status.State && (status.State === 'Stopped' || status.State === 'Error')
            ? { pendingSends: withPending(state.pendingSends, key, pending.map(p => p.notTaken ? p : { ...p, notTaken: true })) }
            : {};
          const connections = state.serverConnections.map(c =>
            c.serverInfo.Id === serverId
              ? { ...c, projects: c.projects.map(p => p.Id === status.Id
                  ? {
                      ...p, State: status.State, UpdatedAt: status.UpdatedAt, CurrentQuestion: status.CurrentQuestion,
                      PendingPermission: status.PendingPermission, PendingQuestion: status.PendingQuestion,
                      PullRequest: status.PullRequest, ParentId: status.ParentId, SlashCommands: status.SlashCommands,
                      Importance: status.Importance, BackgroundTasks: status.BackgroundTasks, Progress: status.Progress,
                      Deleting: status.Deleting, Hidden: status.Hidden, RateLimited: status.RateLimited,
                    }
                  : p) }
              : c
          );
          const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(connections, state.profileFilter, state.sidebarGroupBy);

          // A delete that failed: the session is back as it was, and its script's lines go
          const deleteFailed = !status.Deleting && state.deleteProgress[key]
            ? { deleteProgress: without(state.deleteProgress, new Set([key])) }
            : {};

          return { serverConnections: connections, profileGroups, inactiveServers, profileFilterOptions, ...notTaken, ...deleteFailed };
        });
      },
      // A live line only counts once its subscription's replay is complete: one broadcast before
      // that is in output.jsonl already, and so in the replay
      onOutputReceived: (projectId, line) => receiveOutput(projectId, [line]),
      onOutputBatch: (projectId, subscription, generation, fromOffset, lines) =>
        receiveOutput(projectId, lines, { subscription, generation, fromOffset }),
      // Ends the replay of the transcript or tile whose subscription it answers, and no other's
      onOutputReplayComplete: (projectId, subscription, generation, offset) => {
        const key = projectKey(serverId, projectId);
        set(state => {
          const updates: Partial<AppState> = {};
          const held = state.transcripts[key];
          if (held && answers(held, subscription)) {
            // Another generation, or output.jsonl shorter than what is held: the transcript is not from this file
            const transcript: Transcript = generation !== held.generation || offset < held.offset
              ? { ...emptyTranscript, offset, generation, subscription, phase: 'live', start: offset }
              : { ...held, phase: 'live' };
            updates.transcripts = { ...state.transcripts, [key]: transcript };
            const sel = state.selectedProject;
            if (sel?.serverId === serverId && sel.projectId === projectId) updates.outputMessages = transcript.messages;
          }
          const tile = state.tiles[key];
          if (state.isTileView && tile && answers(tile, subscription)) {
            updates.tileLoading = { ...state.tileLoading, [key]: false };
            // No batch came in this generation: the tile's lines, if any, are not from this file. A tail
            // that replayed nothing resumes from the end of the file
            const restart = generation !== tile.generation;
            if (restart) updates.tileMessages = { ...state.tileMessages, [key]: [] };
            updates.tiles = { ...state.tiles, [key]: { ...tile, generation, offset: restart ? offset : Math.max(tile.offset, offset) } };
          }
          return updates;
        });
      },
      // /clear: the output started over in a new generation. A live transcript or tile drops what it holds, and
      // takes the new file's lines from its start; one still replaying meets the new generation in its replay
      onOutputRestarted: (projectId, generation) => {
        const key = projectKey(serverId, projectId);
        set(state => {
          const updates: Partial<AppState> = {};
          const held = state.transcripts[key];
          if (held?.phase === 'live') {
            updates.transcripts = { ...state.transcripts, [key]: { ...held, messages: [], offset: 0, start: 0, prepended: 0, generation } };
            // A /clear sent from here is done: its output started over
            const pending = state.pendingSends[key];
            if (pending) updates.pendingSends = withPending(state.pendingSends, key, pending.filter(p => !p.text.trimStart().startsWith('/')));
            const sel = state.selectedProject;
            if (sel?.serverId === serverId && sel.projectId === projectId) {
              updates.outputMessages = [];
            }
          }
          const tile = state.tiles[key];
          if (state.isTileView && tile && !state.tileLoading[key]) {
            updates.tileMessages = { ...state.tileMessages, [key]: [] };
            updates.tiles = { ...state.tiles, [key]: { ...tile, offset: 0, generation } };
          }
          return updates;
        });
      },
      // A delete script's lines, while its session is being deleted (#599); a create's are not shown
      onCreationProgress: (projectId, message) => set(state => {
        const key = projectKey(serverId, projectId);
        if (!state.getConnection(serverId)?.projects.some(p => p.Id === projectId && p.Deleting)) return {};
        const lines = [...(state.deleteProgress[key] ?? []), message].slice(-DELETE_PROGRESS_LINES);
        return { deleteProgress: { ...state.deleteProgress, [key]: lines } };
      }),
    });

    try {
      const hubUrl = api.getHubUrl(serverId);
      const hubOptions = api.getHubOptions();
      console.info(`[store] connectServer: hub.connect(${hubUrl})...`);
      await conn.hub.connect(hubUrl, hubOptions);
      console.info(`[store] connectServer: connected, catching up...`);
      await caughtUp;
      console.info(`[store] connectServer: ${serverId} ready`);
    } catch (err) {
      console.error(`[store] connectServer ${serverId} failed:`, err);
      // The hub retries a server that is down (reconnecting), until disconnected
      updateConn({ connectionState: conn.hub.state });
    }
  },

  disconnectServer: async (serverId) => {
    const conn = get().getConnection(serverId);
    if (conn) {
      await conn.hub.disconnect();
      set(state => {
        const connections = state.serverConnections.map(c =>
          c.serverInfo.Id === serverId
            ? { ...c, projects: [], roots: [], profiles: [], usage: [], connectionState: 'disconnected' as ConnectionState }
            : c
        );
        const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(connections, state.profileFilter, state.sidebarGroupBy);
        return { serverConnections: connections, profileGroups, inactiveServers, profileFilterOptions };
      });
    }
  },

  retryServers: () => {
    for (const conn of get().serverConnections) {
      // A connection being retried, or a first connect in flight: the hub restarts an attempt that hangs
      if (conn.connectionState === 'reconnecting' || conn.connectionState === 'connecting') conn.hub.retryNow();
      // As loadServers' auto-connect: a stopped codespace needs starting first
      else if (conn.connectionState === 'disconnected' && !(conn.serverInfo.Type === 'github' && conn.serverInfo.State === 'Stopped')) {
        get().connectServer(conn.serverInfo.Id).catch(err => console.warn('[store] retry failed:', conn.serverInfo.Id, err));
      }
    }
  },

  projectsListed: {},
  refreshProjects: async (serverId) => {
    const conn = get().getConnection(serverId);
    if (!conn || conn.connectionState !== 'connected') return;
    try {
      console.info(`[store] refreshProjects: ${serverId}`);
      const [projects, roots, profiles] = await Promise.all([
        conn.hub.listProjects(),
        conn.hub.listProjectRoots(),
        conn.hub.listProfiles(),
      ]);
      console.info(`[store] refreshProjects: ${serverId} -> ${projects.length} projects, ${roots.length} roots, ${profiles.length} profiles`);
      // The readings are no part of the lists: one that fails leaves the bars out, and the lists as they are
      conn.hub.getUsage()
        .then(usage => setUsage(serverId, usage))
        .catch(err => console.warn('[store] getUsage failed:', serverId, err));
      if (projects.length > 0) console.debug('[store] projects sample:', JSON.stringify(projects[0]));
      set(state => {
        const connections = state.serverConnections.map(c =>
          c.serverInfo.Id === serverId ? { ...c, projects, roots, profiles } : c
        );
        // What is held for a project this server no longer has goes with it, as when it was deleted
        const updates = forgotten(state, goneKeys(state, serverId, projects));
        const { profileGroups, inactiveServers, profileFilterOptions } = rebuildHierarchy(connections, state.profileFilter, state.sidebarGroupBy);
        return {
          serverConnections: connections, profileGroups, inactiveServers, profileFilterOptions,
          ...updates,
          projectsListed: { ...state.projectsListed, [serverId]: true },
          foldedHeaders: prunedHeaders(state, serverId, connections),
        };
      });
    } catch (err) {
      console.error('Failed to refresh projects:', err);
    }
  },

  // ── Selection ─────────────────────────────────────────────

  selectedProject: null,
  selectProject: (serverId, projectId) => set(state => {
    const key = projectKey(serverId, projectId);
    const messages = state.transcripts[key]?.messages ?? [];
    return { ...revealed(state, key), selectedProject: { serverId, projectId }, activePage: null, outputMessages: messages };
  }),
  clearSelection: () => set({ selectedProject: null, outputMessages: [] }),
  openCreatedProject: (serverId, status) => {
    // The call can return before or after the broadcast: listing it twice keeps one entry
    set(state => listed(state, serverId, summaryOf(status)));
    get().selectProject(serverId, status.Id);
  },

  // ── Output ────────────────────────────────────────────────

  transcripts: {},
  subscribeOutput: async (serverId, projectId) => {
    const conn = get().getConnection(serverId);
    if (!conn) return;
    const key = projectKey(serverId, projectId);
    const held = get().transcripts[key] ?? emptyTranscript;
    // Open now; subscribed when the server connects. Only this subscription's replay is taken from here on
    const subscription = conn.connectionState === 'connected' ? newSubscription() : null;
    set(state => ({ transcripts: { ...state.transcripts, [key]: { ...held, phase: 'replaying', subscription } } }));
    if (!subscription) return;
    try {
      // Holding nothing, it opens from the last compaction: "Show earlier" reads what came before (#621)
      await conn.hub.subscribeProject(projectId, held.offset > 0 ? held.offset : FROM_LAST_COMPACTION, subscription, held.generation);
    } catch (err) {
      // Refused (the server has no such project yet, say): open and unsubscribed again, so it is
      // subscribed afresh when the project is created or the server next connects
      set(state => state.transcripts[key]?.subscription === subscription
        ? { transcripts: { ...state.transcripts, [key]: { ...state.transcripts[key], subscription: null } } }
        : {});
      throw err;
    }
  },
  showEarlierOutput: async (serverId, projectId) => {
    const conn = get().getConnection(serverId);
    const key = projectKey(serverId, projectId);
    const held = get().transcripts[key];
    if (conn?.connectionState !== 'connected' || !held || held.start <= 0 || held.generation === null || held.loadingEarlier) return;
    const { start, generation } = held;
    /** Changes the transcript; the lines read are added only while its lines are in the same file and still start where they did. */
    const update = (change: (t: Transcript, same: boolean) => Partial<Transcript>) => set(state => {
      const t = state.transcripts[key];
      if (!t) return {};
      const transcript = { ...t, ...change(t, t.generation === generation && t.start === start) };
      const sel = state.selectedProject;
      const shown = sel?.serverId === serverId && sel.projectId === projectId && transcript.messages !== t.messages;
      return { transcripts: { ...state.transcripts, [key]: transcript }, ...(shown ? { outputMessages: transcript.messages } : {}) };
    });
    update(() => ({ loadingEarlier: true }));
    let earlier: { lines: OutputMessage[]; from: number } | null = null;
    try {
      // The part, in bounded reads from its latest lines back to its compaction (or the start)
      let lines: OutputMessage[] = [];
      for (let from = start, partStart = false; ;) {
        const read = await conn.hub.getEarlierOutput(projectId, generation, from);
        // The output started over (its OutputRestarted drops what is held), or the read went nowhere
        if (read.generation !== generation || read.fromOffset >= from) break;
        lines = [...read.lines, ...lines];
        ({ fromOffset: from, partStart } = read);
        if (partStart) {
          earlier = { lines, from };
          break;
        }
      }
    } finally {
      // Only lines before the first held, so none is held twice
      const added = earlier?.lines.filter(l => l.offset <= start).map(l => l.message) ?? [];
      update((t, same) => earlier && same
        ? { messages: [...added, ...t.messages], start: earlier.from, prepended: t.prepended + added.length, loadingEarlier: false }
        : { loadingEarlier: false });
    }
  },
  unsubscribeOutput: async (serverId, projectId) => {
    const key = projectKey(serverId, projectId);
    set(state => state.transcripts[key]
      ? { transcripts: { ...state.transcripts, [key]: { ...state.transcripts[key], phase: 'idle', subscription: null } } }
      : {});
    await unsubscribe(serverId, projectId);
  },
  subscribeTail: (serverId, projectId, turns) => openTail(serverId, projectId, -turns),
  unsubscribeTail: async (serverId, projectId) => {
    const key = projectKey(serverId, projectId);
    set(state => state.tiles[key] ? { tiles: without(state.tiles, new Set([key])) } : {});
    await unsubscribe(serverId, projectId);
  },
  outputMessages: [],

  // ── Permissions and AskUserQuestion ──────────────────────

  respondToPermission: async (serverId, projectId, requestId, decision) => {
    await hubFor(serverId).respondToPermission(projectId, requestId, decision);
  },
  getPermissionDetail: async (serverId, projectId, requestId) => await hubFor(serverId).getPermissionDetail(projectId, requestId),
  answerQuestion: async (serverId, projectId, requestId, answers) => {
    await hubFor(serverId).answerQuestion(projectId, requestId, answers);
  },

  attention: [],
  homeView: 'inbox',
  setHomeView: (view) => set({ homeView: view }),
  inboxFocus: null,
  openInboxItem: (serverId, projectId) => set({
    activePage: null, selectedProject: null, outputMessages: [], homeView: 'inbox',
    inboxFocus: { key: projectKey(serverId, projectId), at: Date.now() },
  }),
  markSeen: async (serverId, projectId) => {
    await hubFor(serverId).markSeen(projectId);
  },
  markOpened: async (serverId, projectId) => {
    await hubFor(serverId).markOpened(projectId);
  },
  setImportance: async (serverId, projectId, importance) => {
    await hubFor(serverId).setImportance(projectId, importance);
  },
  setHidden: async (serverId, projectId, hidden) => {
    await hubFor(serverId).setHidden(projectId, hidden);
  },
  replyAndResume: async (serverId, projectId, text) => {
    await hubFor(serverId).replyAndResume(projectId, text);
  },
  pendingSends: {},
  sendReply: async (serverId, projectId, text) => {
    // With a permission prompt or a question open, the server takes the text as its answer or denial
    // and writes nothing to claude: no echo would ever come for it
    const project = get().getConnection(serverId)?.projects.find(p => p.Id === projectId);
    if (project?.PendingPermission || project?.PendingQuestion) return get().replyAndResume(serverId, projectId, text);
    const key = projectKey(serverId, projectId);
    const held = get().transcripts[key] ?? emptyTranscript;
    const sent: PendingSend = { id: `p${++pendingIds}`, text, offset: held.offset, generation: held.generation, notTaken: false };
    set(state => ({ pendingSends: withPending(state.pendingSends, key, [...state.pendingSends[key] ?? [], sent]) }));
    try {
      await get().replyAndResume(serverId, projectId, text);
    } catch (err) {
      set(state => ({ pendingSends: withPending(state.pendingSends, key, (state.pendingSends[key] ?? []).filter(p => p !== sent)) }));
      throw err;
    }
  },
  inboxDrafts: {},
  setInboxDraft: (serverId, projectId, patch) => set(state => {
    const key = projectKey(serverId, projectId);
    const draft: InboxDraft = { ...(state.inboxDrafts[key] ?? { reply: '', deny: null }), ...patch };
    const inboxDrafts = { ...state.inboxDrafts };
    if (draft.reply || draft.deny?.message) inboxDrafts[key] = draft;
    else delete inboxDrafts[key];
    return { inboxDrafts };
  }),
  deleteProgress: {},
  composerDrafts: {},
  setComposerDraft: (serverId, projectId, text) => set(state => {
    const key = projectKey(serverId, projectId);
    const composerDrafts = { ...state.composerDrafts };
    if (text) composerDrafts[key] = text;
    else delete composerDrafts[key];
    return { composerDrafts };
  }),

  // ── Tile view ─────────────────────────────────────────────

  isTileView: false,
  setTileView: (tile) => set({ isTileView: tile, tileMessages: {}, tileLoading: {}, tiles: {}, selectedProject: null, outputMessages: [] }),
  tileMessages: {},
  tileLoading: {},
  tiles: {},
  setTileLoading: (key, loading) => set(state => ({ tileLoading: { ...state.tileLoading, [key]: loading } })),
  clearTileMessages: () => set({ tileMessages: {}, tileLoading: {}, tiles: {} }),

  // ── UI pages ────────────────────────────────────────────────

  activePage: null,
  setActivePage: (page) => set({ activePage: page }),
  closePage: () => set({ activePage: null }),

  // Feature visibility (persisted to localStorage)
  featureProfiles: localStorage.getItem('godmode-feature-profiles') !== 'false',
  setFeatureFlag: (flag, value) => {
    localStorage.setItem(`godmode-${flag.replace('feature', 'feature-').toLowerCase()}`, String(value));
    set({ [flag]: value });
  },
  };
});

/**
 * The session this window's main view shows (#549): the selected project, unless a page covers it. On a phone that is
 * the project screen; in tile mode, a tile opened full size. Each window (a profile's own, #338) has its own page and
 * store, so its own. The inbox, its count and the left list's needs-you dots leave this session's item out, as the
 * view shows it already, with the same means to answer; the shell hears it (`session.open`) to hold its notification.
 */
export const openSessionKey = (s: Pick<AppState, 'selectedProject' | 'activePage'>): ProjectKey | null =>
  s.activePage === null && s.selectedProject ? projectKey(s.selectedProject.serverId, s.selectedProject.projectId) : null;
