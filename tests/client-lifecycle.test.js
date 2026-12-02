const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const assert = require('node:assert/strict');
const test = require('node:test');
const source = fs.readFileSync(path.join(__dirname, '../src/Emby.SyncPlay/Web/client.js'), 'utf8');

// Execute the entire client closure. Only browser boot/rendering are replaced;
// membership, message, request and timer functions are the production functions.
function fixture() {
    let now = 10000, serial = 0;
    const tasks = new Map(), messages = [];
    const window = {
        setTimeout(fn, delay = 0) { const id = ++serial; tasks.set(id, { fn, at: now + delay }); return id; },
        clearTimeout: id => tasks.delete(id), setInterval: () => ++serial, clearInterval() {},
        location: { origin: 'http://example.test', pathname: '/web/index.html', hash: '', search: '' }
    };
    const navigator = {};
    const context = vm.createContext({ window, navigator, messages,
        document: { querySelectorAll: () => [], querySelector: () => null }, history: { replaceState() {} },
        performance: { now: () => now }, Date: class extends Date { static now() { return now; } },
        console: { warn() {}, debug() {}, error() {} }, Promise });
    const hook = 'renderAll=function(){};showNotice=function(m){messages.push(m);};setPanelMessage=showNotice;' +
        'globalThis.client={state,applyCommand,clearRoomState,applyJoinResult,onServerMessage,playExpectedMedia,joinRoom,' +
        'closeRoom,recordClockSample,copyInviteLink,applyRoomState,sendHeartbeat,pollRoomState,sendControl,apiRequest,' +
        'beginLocalSeek,finishLocalSeek,isExpectedMedia,getCurrentItemId,getPlaybackPositionSeconds,alignVideo,' +
        'reconcileRoomPlayback,scheduleLoadAlignment,openRoomPlayback,getInviteCode,executeCommand};';
    assert.match(source, /waitForEmby\(\);\s*\}\)\(\);\s*$/);
    vm.runInContext(source.replace(/    waitForEmby\(\);\s*\}\)\(\);\s*$/, hook + '})();'), context);
    const client = context.client;
    const video = { currentTime: 10, duration: 600, readyState: 4, paused: true, playbackRate: 1,
        currentSrc: '/Videos/42/stream', plays: 0, pauses: 0,
        play() { this.plays++; this.paused = false; return Promise.resolve(); },
        pause() { this.pauses++; this.paused = true; } };
    Object.assign(client.state, { video, memberToken: 'old', mediaEpoch: 1, expectedItemId: 42,
        room: { Code: '111', MemberToken: 'old', ItemId: 42, MediaEpoch: 1, Revision: 1, State: 'Paused',
            MediaTransitionState: 'None', ReferenceUnixMs: now, ServerUnixMs: now, PositionTicks: 100000000 } });
    function command(extra = {}) { return { RoomCode: '111', MemberToken: 'old', Kind: 'Play', MediaEpoch: 1,
        RoomRevision: 1, ItemId: 42, State: 'Playing', PositionTicks: 100000000, ReferenceUnixMs: now,
        ExecuteAtUnixMs: now, ...extra }; }
    async function advance(ms) {
        const end = now + ms;
        for (let n = 0; n < 100; n++) {
            const next = [...tasks].filter(([, t]) => t.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
            if (!next) break;
            now = next[1].at; tasks.delete(next[0]); next[1].fn();
            await Promise.resolve(); await Promise.resolve();
        }
        now = end;
        await Promise.resolve();
    }
    return { client, video, command, advance, tasks, messages, navigator };
}

test('leaving cancels delayed playback and rejects old room messages', async () => {
    const f = fixture(), c = f.client;
    c.applyCommand(f.command({ ExecuteAtUnixMs: 10300 }));
    c.clearRoomState();
    await f.advance(300);
    assert.equal(f.video.plays, 0);
    c.applyJoinResult({ MemberToken: 'new', Room: { Code: '222', ItemId: 42, MediaEpoch: 1, Revision: 1,
        State: 'Paused', PositionTicks: 100000000, MediaTransitionState: 'None' } });
    c.onServerMessage({ MessageType: 'SyncPlayRoomClosed', Data: { Code: '111', MemberToken: 'old' } });
    c.onServerMessage({ MessageType: 'SyncPlayRoomState', Data: { Code: '111', MemberToken: 'old', MediaEpoch: 99 } });
    c.onServerMessage({ MessageType: 'SyncPlayCommand', Data: f.command({ MediaEpoch: 99 }) });
    await f.advance(500);
    assert.equal(c.state.room.Code, '222');
    assert.equal(c.state.memberToken, 'new');
    assert.equal(f.video.plays, 0);
});

test('asynchronous media lookup cannot play after leaving or changing media', async () => {
    for (const leave of [true, false]) {
        const f = fixture(), c = f.client; let resolve, plays = 0;
        c.state.apiClient = { getCurrentUserId: () => 1, getItem: () => new Promise(r => resolve = r) };
        c.state.playbackManager = { play: async () => plays++ };
        const pending = c.playExpectedMedia(f.command({ Kind: 'Load' }));
        if (leave) c.clearRoomState(); else { c.state.mediaEpoch++; c.state.expectedItemId = 84; }
        resolve({ Id: 42 }); await pending;
        assert.equal(plays, 0);
    }
});

test('joining over HTTP without an entry-specific option loads once; empty rooms wait', async () => {
    for (const itemId of [42, 0]) {
        const f = fixture(), c = f.client; c.clearRoomState(); f.video.currentSrc = '/Videos/84/stream';
        let loads = 0;
        const room = { Code: '123', MemberToken: 'joined', ItemId: itemId, MediaEpoch: 1, Revision: 2,
            State: 'Paused', MediaTransitionState: itemId ? 'None' : 'AwaitingHostPlayback',
            PositionTicks: 100000000, ReferenceUnixMs: 10000, ServerUnixMs: 10000, IsCurrentMemberMediaLoading: Boolean(itemId) };
        c.state.apiClient = { getUrl: p => p, ajax: async () => ({ Room: room, MemberToken: 'joined', Accepted: true }),
            getCurrentUserId: () => 1, getItem: async () => ({ Id: itemId }) };
        c.state.playbackManager = { getPlayerInfo: () => ({ item: { Id: 84 } }), play: async () => loads++ };
        await c.joinRoom('123'); await f.advance(2000);
        assert.equal(loads, itemId ? 1 : 0);
    }
});

test('concurrent load requests for one media share a single playback operation', async () => {
    const f = fixture(), c = f.client; let resolve, loads = 0;
    c.state.apiClient = { getCurrentUserId: () => 1, getItem: () => new Promise(r => resolve = r) };
    c.state.playbackManager = { play: async () => loads++ };
    const first = c.playExpectedMedia(f.command({ Kind: 'Load' }));
    const second = c.playExpectedMedia(f.command({ Kind: 'Load' }));
    assert.equal(first, second);
    resolve({ Id: 42 }); await first;
    assert.equal(loads, 1);
});

test('state snapshots respect the same future resume deadline as pushed commands', async () => {
    const f = fixture(), c = f.client;
    c.state.room.State = 'Holding';
    c.applyCommand(f.command({ Kind: 'Resume', RoomRevision: 2, ReferenceUnixMs: 10300, ExecuteAtUnixMs: 10300 }));
    c.applyRoomState({ ...c.state.room, State: 'Playing', Revision: 2, ReferenceUnixMs: 10300 }, 'http');
    assert.equal(f.video.plays, 0);
    await f.advance(299); assert.equal(f.video.plays, 0);
    await f.advance(1); assert.equal(f.video.plays, 1);
});

test('a newer media epoch is not rejected by the preceding media revision', async () => {
    const f = fixture(), c = f.client;
    c.state.room.Revision = 99; f.video.currentSrc = '/Videos/84/stream';
    await c.applyCommand(f.command({ Kind: 'Load', ItemId: 84, MediaEpoch: 2, RoomRevision: 2, State: 'Paused' }));
    assert.equal(c.state.expectedItemId, 84);
    assert.equal(c.state.mediaEpoch, 2);
});

test('clock samples are bounded and old lowest-RTT samples expire', async () => {
    const f = fixture(), c = f.client;
    c.recordClockSample(1, 1500);
    for (let i = 0; i < 100; i++) c.recordClockSample(2, 0);
    assert.equal(c.state.clockOffsetMs, 0);
    assert.equal(c.state.clockSamples.length, 32);
    await f.advance(61000); c.recordClockSample(5, 100);
    assert.equal(c.state.clockSamples.length, 1);
    assert.equal(c.state.clockOffsetMs, 100);
    assert.equal('clockRequests' in c.state, false);
});

test('heartbeats have one in-flight request and fresh responses suppress redundant polls', async () => {
    const f = fixture(), c = f.client; let resolve, calls = 0, timeout;
    c.state.apiClient = { getUrl: p => p, ajax: options => { calls++; timeout = options.timeout; return new Promise(r => resolve = r); } };
    const first = c.sendHeartbeat();
    for (let i = 0; i < 30; i++) c.sendHeartbeat();
    assert.equal(calls, 1); assert.equal(timeout, 5000);
    resolve({ Accepted: true, Room: c.state.room, ServerReceiveUnixMs: 10000, ServerSendUnixMs: 10000 });
    await first; await c.pollRoomState();
    assert.equal(calls, 1);
    await f.advance(1600); const poll = c.pollRoomState(); assert.equal(calls, 2);
    resolve({ MemberToken: 'old', Room: c.state.room }); await poll;
});

test('failed heartbeat backs off instead of flooding the failing transport', async () => {
    const f = fixture(), c = f.client; let calls = 0;
    c.state.apiClient = { getUrl: p => p, ajax: async () => { calls++; throw new Error('offline'); } };
    await c.sendHeartbeat(); c.sendHeartbeat(); await c.pollRoomState();
    assert.equal(calls, 1);
    await f.advance(500); await c.sendHeartbeat(); assert.equal(calls, 2);
});

test('missing or rejected clipboard API displays the invitation URL', async () => {
    const f = fixture(); f.client.copyInviteLink();
    assert.match(f.messages[0], /#syncplay=111$/);
    f.navigator.clipboard = { writeText: () => { throw new Error('denied'); } };
    f.client.copyInviteLink(); await Promise.resolve(); await Promise.resolve(); await Promise.resolve();
    assert.equal(f.messages.length, 2);
    assert.match(f.messages[1], /#syncplay=111$/);
});

test('native media-opening seeks are not mistaken for user seeks in a waiting or loading room', () => {
    const f = fixture(), c = f.client;
    for (const transition of ['AwaitingHostPlayback', 'LoadingMembers']) {
        c.state.room.MediaTransitionState = transition;
        c.beginLocalSeek(f.video);
        assert.equal(c.state.localSeekInProgress, false);
    }
    c.state.room.MediaTransitionState = 'None';
    c.state.activeParticipant = true;
    c.beginLocalSeek(f.video);
    assert.equal(c.state.localSeekInProgress, true);
});

test('acknowledged local controls release protection promptly without changing a later membership', async () => {
    const f = fixture(), c = f.client; let resolve;
    c.state.apiClient = {getUrl:p=>p,ajax:()=>new Promise(r=>resolve=r)};
    const first = c.sendControl('Pause',true);
    resolve({Accepted:true,Room:c.state.room}); await first;
    assert.equal(c.state.localControlUntil,10100);
    const second = c.sendControl('Pause',true);
    c.clearRoomState();
    resolve({Accepted:true});
    await second;
    assert.equal(c.state.localControlUntil,0);
});

test('real Emby playbackManager APIs identify HLS blob and STRM streams', async () => {
    const f = fixture(), c = f.client;
    const sent = [];
    f.video.currentSrc = 'blob:https://emby.local/hls-session';
    f.video.paused = false;
    c.state.room.State = 'Playing';
    c.state.activeParticipant = true;
    c.state.playbackManager = {
        getPlayerInfo: () => ({ name: 'Html Video Player', id: 'htmlvideoplayer', isLocalPlayer: true, supportedCommands: [] }),
        currentItem: () => ({ Id: '42', Name: 'Episode 1' }),
        getPlayerState: () => ({ NowPlayingItem: { Id: '42' }, PlayState: { PositionTicks: 100000000, PlayMethod: 'DirectStream' } })
    };
    c.state.apiClient = {
        getUrl: p => p,
        ajax: async opts => { sent.push(JSON.parse(opts.data)); return { Accepted: true, Room: c.state.room }; }
    };
    assert.equal(c.getCurrentItemId(), 42);
    assert.equal(c.isExpectedMedia(f.video), true);
    await c.sendHeartbeat();
    f.video.paused = true;
    await c.sendControl('Pause');
    assert.equal(sent.length, 2);
    assert.equal(sent[1].Data.Kind, 'Pause');
});

test('transcoding offset maps absolute playback time and delegates out-of-window seeks to playbackManager.seek', () => {
    const f = fixture(), c = f.client;
    const managerSeeks = [];
    f.video.currentSrc = 'blob:https://emby.local/transcode';
    f.video.currentTime = 5;
    f.video.duration = 60;
    c.state.playbackManager = {
        currentItem: () => ({ Id: '42' }),
        getPlayerState: () => ({
            NowPlayingItem: { Id: '42', RunTimeTicks: 3600 * 1e7 },
            PlayState: { PositionTicks: 1205 * 1e7, PlayMethod: 'Transcode' }
        }),
        seek: ticks => managerSeeks.push(ticks)
    };
    assert.equal(c.getPlaybackPositionSeconds(f.video), 1205);
    c.alignVideo(f.video, 1220, true);
    assert.equal(f.video.currentTime, 20);
    assert.equal(managerSeeks.length, 0);
    c.alignVideo(f.video, 1800, true);
    assert.deepEqual(managerSeeks, [1800 * 1e7]);
});

test('paused keyframe drift does not loop suppressUntil and block user play', async () => {
    const f = fixture(), c = f.client;
    const sent = [];
    Object.defineProperty(f.video, 'currentTime', { get: () => 119.5, set: () => {} });
    c.state.activeParticipant = true;
    c.state.room.State = 'Paused';
    c.state.room.PositionTicks = 120 * 1e7;
    c.state.apiClient = {
        getUrl: p => p,
        ajax: async opts => { sent.push(JSON.parse(opts.data)); return { Accepted: true, Room: c.state.room }; }
    };
    for (let i = 0; i < 4; i++) {
        c.reconcileRoomPlayback(c.state.room, c.state.room, 'http-event');
        await f.advance(250);
    }
    assert.equal(f.video.pauses, 1);
    f.video.paused = false;
    const accepted = await c.sendControl('Play');
    assert.equal(accepted, true);
    assert.equal(sent.at(-1).Data.Kind, 'Play');
});

test('paused room load blocks automatic Emby play and keyframe snap suppresses seek echo', async () => {
    const f = fixture(), c = f.client;
    const sent = [];
    c.state.apiClient = {
        getUrl: p => p,
        ajax: async opts => { sent.push(JSON.parse(opts.data)); return { Accepted: true, Room: c.state.room }; }
    };
    f.video.readyState = 0;
    f.video.paused = true;
    c.state.activeParticipant = false;
    c.state.room.IsCurrentMemberMediaLoading = true;
    c.scheduleLoadAlignment(f.video, f.command({ Kind: 'Load', State: 'Paused' }));
    await f.advance(200);
    f.video.readyState = 3;
    f.video.paused = false;
    assert.equal(await c.sendControl('Play'), false);
    assert.equal(f.video.paused, true);
    assert.equal(sent.length, 0);

    c.state.activeParticipant = true;
    c.state.room.IsCurrentMemberMediaLoading = false;
    c.state.room.State = 'Playing';
    let pos = 10;
    Object.defineProperty(f.video, 'currentTime', { get: () => pos, set: v => { pos = v - 1.2; } });
    c.alignVideo(f.video, 600, true);
    c.beginLocalSeek(f.video);
    c.finishLocalSeek(f.video);
    await Promise.resolve();
    assert.equal(sent.length, 0);
});

test('join calibrates initial clock offset, creator media switch avoids self-reload, and close uses POST', async () => {
    const f = fixture(), c = f.client;
    const calls = [];
    let playedStartTicks = null;
    let playCalls = 0;
    c.clearRoomState();
    c.state.video = null;
    c.state.playbackManager = {
        play: async opts => { playCalls++; playedStartTicks = opts.startPositionTicks; }
    };
    c.state.apiClient = {
        getUrl: p => p,
        getCurrentUserId: () => 'u1',
        getItem: async (_u, id) => ({ Id: id }),
        ajax: async opts => {
            calls.push({ url: opts.url, method: opts.type, data: opts.data ? JSON.parse(opts.data) : null });
            if (opts.url.includes('/Join')) {
                return {
                    MemberToken: 'tok-join',
                    Room: {
                        Code: '321', MemberToken: 'tok-join', ItemId: 42, MediaEpoch: 1, Revision: 2,
                        State: 'Playing', MediaTransitionState: 'None',
                        PositionTicks: 600 * 1e7, ReferenceUnixMs: 2000, ServerUnixMs: 2000
                    }
                };
            }
            return true;
        }
    };
    await c.joinRoom('321');
    assert.equal(c.state.clockOffsetMs, -8000);
    assert.equal(playedStartTicks, 600 * 1e7);
    assert.equal(playCalls, 1);

    // Creator media switch over HTTP must not invoke playExpectedMedia again.
    c.state.room.IsCreator = true;
    c.applyRoomState({
        ...c.state.room, ItemId: 84, MediaEpoch: 2, Revision: 3,
        State: 'Holding', MediaTransitionState: 'LoadingMembers', IsCreator: true
    }, 'http');
    assert.equal(playCalls, 1);

    await c.closeRoom();
    const closeCall = calls.find(item => item.url.includes('/Close'));
    assert.ok(closeCall);
    assert.equal(closeCall.method, 'POST');
    assert.equal(closeCall.data.MemberToken, 'tok-join');
});

test('directional control suppression blocks echo without swallowing opposite user action', async () => {
    const f = fixture(), c = f.client;
    const sent = [];
    c.state.activeParticipant = true;
    c.state.room.State = 'Playing';
    c.state.apiClient = {
        getUrl: p => p,
        ajax: async opts => { sent.push(JSON.parse(opts.data)); return { Accepted: true, Room: c.state.room }; }
    };
    c.executeCommand(f.video, f.command({ Kind: 'Hold', State: 'Holding' }));
    await f.advance(200);
    c.executeCommand(f.video, f.command({ Kind: 'Resume', State: 'Playing' }));
    await f.advance(100);
    // Echo Play is suppressed, while stale Hold suppression is cleared so immediate user Pause goes through.
    assert.equal(await c.sendControl('Play'), false);
    f.video.paused = true;
    assert.equal(await c.sendControl('Pause'), true);
    assert.equal(sent.length, 1);
    assert.equal(sent[0].Data.Kind, 'Pause');
});
