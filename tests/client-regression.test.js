const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const test = require('node:test');
const source = fs.readFileSync(require('node:path').join(__dirname, '../src/Emby.SyncPlay/Web/client.js'), 'utf8');
function extract(name) {
  const start = source.indexOf('function ' + name + '(');
  assert.ok(start >= 0);
  const open = source.indexOf('{', start);
  let depth = 0;
  for(let i = open; i < source.length; i++) {
    if(source[i] === '{') depth++;
    if(source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
  }
}
function context(names, extra = {}) {
  const c = vm.createContext({state: {}, getValue: (o,a,b) => o && (o[a] ?? o[b]),
    performance: {now: () => 10000}, Date, Promise, console, ...extra});
  for(const name of names) vm.runInContext((source.includes('async function ' + name + '(') ? 'async ' : '') + extract(name), c);
  return c;
}

test('API errors preserve playback guidance for fetch and legacy transports', async () => {
  const c=context(['getApiErrorMessage']);
  const data={ErrorCode:'SyncPlayPlaybackRequired',Message:'playback required'};
  for (const error of [
    {status:400,responseJSON:data},
    {status:400,responseText:JSON.stringify(data)},
    {status:400,clone:()=>({json:async()=>data})}
  ]) assert.match(await c.getApiErrorMessage(error),/先播放视频/);
  assert.match(await c.getApiErrorMessage({status:500,responseText:'<html>secret</html>'}),/HTTP 500/);
  assert.doesNotMatch(await c.getApiErrorMessage({status:500,responseJSON:{Message:'secret stack'}}),/secret/);
  assert.match(await c.getApiErrorMessage({status:401}),/重新登录/);
  assert.match(await c.getApiErrorMessage({status:400,clone:()=>({json:async()=>{throw Error();}})}),/HTTP 400/);
});

test('API request error reaches visible message while successful payload is unchanged', async () => {
  let displayed;
  const data={MemberToken:'ok'};
  const c=context(['apiRequest','getApiErrorMessage','showError'],{
    state:{apiClient:{getUrl:p=>p,ajax:async()=>data}},
    setPanelMessage:m=>displayed=m,console:{error:()=>{}}
  });
  assert.equal(await c.apiRequest('SyncPlay/Rooms','POST',{}),data);
  c.state.apiClient.ajax=async()=>{throw {status:400,responseJSON:{ErrorCode:'SyncPlayPlaybackRequired'}};};
  try {await c.apiRequest('SyncPlay/Rooms','POST',{});assert.fail('expected rejection');}
  catch(e) {c.showError(e);}
  assert.match(displayed,/先播放视频/);
});

test('create entry exists in header and player even when media title is unavailable', () => {
  const c=context(['renderCreateRoomButton','renderHeaderMenu','renderLobby'], {
    state:{room:null},text:{title:'同步房间',noPlayback:'请先播放视频'},
    getInviteCode:()=>'',getCurrentMediaName:()=>'',escapeHtml:s=>s
  });
  for(const markup of [c.renderHeaderMenu(),c.renderLobby()]) {
    const button=markup.match(/<button[^>]*syncPlay-createButton[^>]*>/);
    assert.ok(button);
    assert.doesNotMatch(button[0],/disabled/);
  }
});

test('empty room playback waits without a video or playback request', async () => {
  let message;
  const c=context(['openRoomPlayback','reconcileRoomPlayback'], {state:{},setPanelMessage:m=>message=m});
  const room={ItemId:0,MediaTransitionState:'AwaitingHostPlayback'};
  await c.openRoomPlayback(room);
  c.reconcileRoomPlayback(room,null,'http');
  assert.match(message,/等待房主/);
});

test('header create binding calls the existing creation handler', () => {
  const bindings=new Map();
  const create=()=>{};
  const c=context(['bindHeaderActions'],{bindClick:(p,s,fn)=>bindings.set(s,fn),
    createRoom:create,closeHeaderMenu:()=>{}});
  c.bindHeaderActions({querySelector:()=>null});
  assert.equal(bindings.get('.syncPlay-createButton'),create);
});

test('create request uses current playback and always clears pending on success or failure', async () => {
  const pending=[];let request,joined,started=0,error;
  const c=context(['createRoom'],{state:{video:{currentTime:12,paused:true}},TICKS_PER_SECOND:10000000,
    setActionPending:(s,v)=>pending.push(v),setPanelMessage:()=>{},
    getPlaybackPositionSeconds:v=>v.currentTime,recordResponseClockSample:()=>{},
    apiRequest:async (...args)=>{request=args;return {MemberToken:'new'};},
    applyJoinResult:r=>joined=r,startRealtime:()=>started++,showError:e=>error=e});
  await c.createRoom({});
  assert.equal(request[0],'SyncPlay/Rooms');assert.equal(request[1],'POST');
  assert.equal(request[2].PositionTicks,120000000);assert.equal(request[2].IsPaused,true);
  assert.equal(joined.MemberToken,'new');assert.equal(started,1);
  c.state.video=null;c.apiRequest=async()=>{throw new Error('请先播放视频');};
  await c.createRoom({});
  assert.equal(error.message,'请先播放视频');assert.equal(started,1);
  assert.deepEqual(pending,[true,false,true,false]);
});
test('regression: old video cannot report new media ready', async () => {
  let sent;
  const c = context(['sendMediaReady','getEventItemId','isVideoReady','isExpectedMedia'], {
    state: {memberToken:'t', mediaEpoch:2, expectedItemId:200, room:{ItemId:200,MediaTransitionState:'LoadingMembers'}},
    getCurrentItemId: () => 100, isAwaitingMediaReady: () => true,
    getPlaybackPositionSeconds: v => v.currentTime,
    getBestRtt: () => 0, TICKS_PER_SECOND:10000000,
    sendEvent: (type,payload) => {sent = payload; return Promise.resolve(true);}
  });
  c.state.video = {readyState:4,currentTime:120,paused:false,currentSrc:'/Videos/100/stream'};
  await c.sendMediaReady(c.state.video);
  assert.equal(sent,undefined);
  c.state.video.currentSrc='/Videos/200/stream';
  await c.sendMediaReady(c.state.video);
  assert.equal(sent.ItemId,200);
});
test('regression: new membership resets room epoch', () => {
  const c = context(['applyJoinResult','applyRoomState','matchesMembership'], {
    state: {memberToken:'old',mediaEpoch:3,room:{Code:'111',MediaEpoch:3,Revision:9}},
    clearRoomState: function() { c.state.room=null;c.state.mediaEpoch=0; },
    reconcileRoomPlayback:()=>{},updateTransitionTicker:()=>{},renderAll:()=>{},
  });
  c.applyJoinResult({MemberToken:'new',Room:{Code:'222',ItemId:0,MediaEpoch:1,Revision:1,MediaTransitionState:'AwaitingHostPlayback'}});
  assert.equal(c.state.memberToken,'new');
  assert.equal(c.state.room.Code,'222');
});
test('regression: load alignment preserves local pause', () => {
  const queue = [];
  const video = {currentTime:10,readyState:4,paused:false,play(){this.paused=false;return Promise.resolve();}};
  const c = context(['scheduleLoadAlignment'], {
    state:{video,loadAlignmentGeneration:0},window:{setTimeout: fn => queue.push(fn)},
    getCommandTargetSeconds: () => 10, getPlaybackPositionSeconds: v => v.currentTime,
    isCurrentMediaRequest:()=>true,isExpectedMedia:()=>true,serverNow:()=>10000,
  });
  c.scheduleLoadAlignment(video,{State:'Playing'});
  video.paused=true;
  queue.shift()();
  assert.equal(video.paused,true);
});
test('regression: old HTTP response is ignored after membership changes', async () => {
  let resolve, applied;
  const c = context(['sendEvent'], {
    state:{apiClient:{},memberToken:'old',room:{Code:'111'},connectionOnline:true},
    getClientInstanceId: () => 'page',apiRequest: () => new Promise(r => resolve=r),
    applyRoomState: room => applied=room,renderAll: () => {},
  });
  const pending=c.sendEvent('SyncPlayHeartbeat',{});
  c.state.memberToken='new';c.state.room={Code:'222'};
  resolve({Accepted:true,Room:{Code:'111',MediaEpoch:5}});
  await pending;
  assert.equal(applied,undefined);
});

test('media identity accepts matching metadata but rejects unknown or detached video', () => {
  const video = {currentSrc:'blob:stream'};
  let current = 200;
  const c = context(['isExpectedMedia'], {state:{video,expectedItemId:200},getCurrentItemId:()=>current});
  assert.equal(c.isExpectedMedia(video),true);
  current=0;
  assert.equal(c.isExpectedMedia(video),false);
  assert.equal(c.isExpectedMedia({currentSrc:'/Videos/200/stream'}),false);
});

test('control retry cannot cross room membership', async () => {
  const queue=[];
  let requests=0;
  const c=context(['sendControlEvent'],{state:{memberToken:'a'},
    sendEvent:()=>{requests++;return Promise.resolve(false);},
    window:{setTimeout:fn=>queue.push(fn)}});
  const pending=c.sendControlEvent({Kind:'Pause'});
  await Promise.resolve();
  c.state.memberToken='b';
  queue.shift()();
  assert.equal(await pending,false);
  assert.equal(requests,1);
});
