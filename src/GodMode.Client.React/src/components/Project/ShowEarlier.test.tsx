// @vitest-environment jsdom
/**
 * A session opens from its last compaction, and "Show earlier" adds each part before it above, one part per press,
 * down to the start (#621). The fake server's output.jsonl is nine lines, `at 10` to `at 90`, compacted where the
 * lines ending at 40 and at 70 start: three parts, 10–30, 40–60 and 70–90.
 */
import { act, type ComponentType, type ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FROM_LAST_COMPACTION } from '../../signalr/types';
import { parseClaudeMessage } from '../../signalr/parseMessage';
import { FakeHub, project, root, connectServers, flush, line, texts } from '../../test/fakeHub';
import { render, click, type Rendered } from '../../test/render';
import { useAppStore } from '../../store';
import { projectKey } from '../../store/projectKey';
import { ProjectView } from './ProjectView';

vi.mock('../../signalr/hub', () => ({ GodModeHub: class {} }));
vi.mock('../../services/hostApi', () => ({
  waitUntilReady: async () => {},
  fetchServers: async () => [],
  subscribeEvents: () => {},
  getHubUrl: (serverId: string) => `http://test/${serverId}`,
  getHubOptions: () => ({}),
}));

// jsdom lays nothing out: this Virtuoso renders every row, with its header, and keeps what the list gave it
const list = vi.hoisted(() => ({ firstItemIndex: 0, keys: [] as string[] }));
vi.mock('react-virtuoso', () => ({
  Virtuoso: <T, C>({ data, itemContent, computeItemKey, components, context, firstItemIndex, className }: {
    data: T[];
    itemContent: (i: number, item: T) => ReactNode;
    computeItemKey: (i: number, item: T) => string;
    components?: { Header?: ComponentType<{ context?: C }> };
    context?: C;
    firstItemIndex?: number;
    className?: string;
  }) => {
    list.firstItemIndex = firstItemIndex ?? 0;
    list.keys = data.map((item, i) => computeItemKey(i, item));
    const Header = components?.Header;
    return (
      <div className={className}>
        {Header && <Header context={context} />}
        {data.map((item, i) => <div key={list.keys[i]}>{itemContent(i, item)}</div>)}
      </div>
    );
  },
}));

const at = (...offsets: number[]) => offsets.map(o => `at ${o}`);
const key = projectKey('A', 'p1');
const store = () => useAppStore.getState();
const boundary = (offset: number) => ({
  offset,
  message: parseClaudeMessage('{"type":"system","subtype":"compact_boundary","compact_metadata":{"trigger":"auto","pre_tokens":1000}}'),
});

const initialState = useAppStore.getState();
let hub: FakeHub;
let view: Rendered;

const showEarlier = () => view.container.querySelector<HTMLButtonElement>('.transcript-earlier-button');
/** Presses "Show earlier" and waits for its reads. */
async function pressShowEarlier() {
  await click(showEarlier()!);
  await act(async () => { for (let i = 0; i < 10; i++) await flush(); });
}

beforeEach(async () => {
  useAppStore.setState(initialState, true);
  hub = new FakeHub([project('p1', 'overseer', 'Idle', '2026-12-20T12:00:00Z')], [root]);
  hub.outputs.p1 = { ends: [10, 20, 30, 40, 50, 60, 70, 80, 90], partStarts: [30, 60] };
  await connectServers({ A: hub });
  store().selectProject('A', 'p1');
  view = await render(<ProjectView serverId="A" projectId="p1" />);
  // Holding nothing, it opens from the last compaction, and the server replays from there
  expect(hub.subscriptions).toEqual([{ projectId: 'p1', fromOffset: FROM_LAST_COMPACTION }]);
  await act(async () => hub.lastReplay('p1').answer(60, [70, 80, 90]));
});

afterEach(() => view.unmount());

describe('a session opened from its last compaction', () => {
  it('shows only its last part, and Show earlier adds each part above, in order, until the start', async () => {
    expect(texts(store().outputMessages)).toEqual(at(70, 80, 90));
    expect(store().transcripts[key]).toMatchObject({ start: 60, offset: 90 });
    const keys = list.keys;
    const first = list.firstItemIndex;

    // Two reads of two lines and one make the part before: added above at once, the rows that were there kept as they were
    hub.earlierReadLines = 2;
    await pressShowEarlier();
    expect(hub.earlierReads.map(r => r.beforeOffset)).toEqual([60, 40]);
    expect(texts(store().outputMessages)).toEqual(at(40, 50, 60, 70, 80, 90));
    expect(list.keys.slice(-keys.length)).toEqual(keys);
    expect(list.firstItemIndex).toBe(first - 3);
    expect(showEarlier()?.textContent).toBe('Show earlier');

    await pressShowEarlier();
    expect(texts(store().outputMessages)).toEqual(at(10, 20, 30, 40, 50, 60, 70, 80, 90));
    expect(list.firstItemIndex).toBe(first - 6);
    expect(store().transcripts[key]).toMatchObject({ start: 0, offset: 90, loadingEarlier: false });

    // At the start, there is nothing earlier
    expect(showEarlier()).toBeNull();
    await act(() => store().showEarlierOutput('A', 'p1'));
    expect(hub.earlierReads).toHaveLength(4);
  });

  it('takes one press at a time, and holds no line twice', async () => {
    await act(async () => {
      const presses = [store().showEarlierOutput('A', 'p1'), store().showEarlierOutput('A', 'p1')];
      expect(store().transcripts[key].loadingEarlier).toBe(true);
      await Promise.all(presses);
    });
    expect(hub.earlierReads).toHaveLength(1);
    expect(texts(store().outputMessages)).toEqual(at(40, 50, 60, 70, 80, 90));
  });

  it('keeps a live line that lands while it reads, after what it holds', async () => {
    hub.onEarlierRead = () => hub.callbacks.onOutputReceived?.('p1', line(100));
    await pressShowEarlier();
    expect(texts(store().outputMessages)).toEqual(at(40, 50, 60, 70, 80, 90, 100));
    expect(store().transcripts[key]).toMatchObject({ start: 30, offset: 100 });
  });

  it('adds nothing when the output started over while it read', async () => {
    hub.onEarlierRead = () => hub.restartOutput('p1', 'g2');
    await pressShowEarlier();
    expect(store().outputMessages).toEqual([]);
    expect(store().transcripts[key]).toMatchObject({ start: 0, offset: 0, generation: 'g2', loadingEarlier: false });
    expect(showEarlier()).toBeNull();
  });

  it('a compaction while it is open changes nothing on screen: its marker comes after what is shown', async () => {
    const keys = list.keys;
    await act(async () => {
      hub.callbacks.onOutputReceived?.('p1', boundary(100));
      hub.callbacks.onOutputReceived?.('p1', line(110));
    });
    expect(list.keys.slice(0, keys.length)).toEqual(keys);
    expect(texts(store().outputMessages.slice(0, 3))).toEqual(at(70, 80, 90));
    expect(view.container.textContent).toContain('Conversation compacted');
    expect(store().transcripts[key]).toMatchObject({ start: 60, offset: 110 });

    // What came before the first compaction it opened from is still the part Show earlier adds
    await pressShowEarlier();
    expect(texts(store().outputMessages.slice(0, 3))).toEqual(at(40, 50, 60));
  });
});
