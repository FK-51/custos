'use strict';

// 適合キットの見える題材（web-socketio）。2人で、1〜5の札を3枚ずつ持ち、交互に1枚ずつ出して、大きい方が勝負に勝つ。3回の勝負で終わる。
// 真実の記録（kit/spec/truth-log.md）を、KIT_TRUTH_PATH があるときだけ書く。キットの制御の口は KIT_CONTROL_PORT があるときだけ開く。
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { DatabaseSync } = require('node:sqlite');
const { Server } = require('socket.io');
const truth = require('./truth');

const PORT = Number(process.env.PORT || 3000);
const DB_PATH = process.env.DB_PATH || '/app/data/game.db';
const TRICK_SUMMARY_MS = 300;
const TURN_MS = 60000;
fs.mkdirSync(path.dirname(DB_PATH), { recursive: true });
const db = new DatabaseSync(DB_PATH);
db.exec(`
  PRAGMA journal_mode = WAL;
  CREATE TABLE IF NOT EXISTS Player (id TEXT PRIMARY KEY, name TEXT NOT NULL, socketId TEXT, reconnectToken TEXT);
  CREATE TABLE IF NOT EXISTS Room (id TEXT PRIMARY KEY, name TEXT NOT NULL, ownerId TEXT NOT NULL, playing INTEGER NOT NULL DEFAULT 0);
  CREATE TABLE IF NOT EXISTS RoomPlayer (roomId TEXT NOT NULL, playerId TEXT NOT NULL, PRIMARY KEY (roomId, playerId));
  CREATE TABLE IF NOT EXISTS GameSession (id TEXT PRIMARY KEY, roomId TEXT NOT NULL, endedAt INTEGER, winner TEXT);
  CREATE TABLE IF NOT EXISTS GameLogAction (id INTEGER PRIMARY KEY AUTOINCREMENT, gameSessionId TEXT NOT NULL, sequenceNumber INTEGER NOT NULL,
    actionType TEXT NOT NULL, playerIndex INTEGER, changesJson TEXT NOT NULL, stateSnapshotJson TEXT);
`);

const games = new Map(); // roomId -> game

const html = fs.readFileSync(path.join(__dirname, 'public', 'index.html'));
const server = http.createServer((req, res) => {
  if (req.url === '/' || req.url === '/index.html') {
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    res.end(html);
    return;
  }
  res.writeHead(404, { 'Content-Type': 'text/plain' });
  res.end('not found');
});
const io = new Server(server, { maxHttpBufferSize: 32 * 1024 });

// 状態（DB の表と、メモリ上の対局）。ハッシュは真実の記録に書く
function state() {
  const tables = {};
  for (const name of ['Player', 'Room', 'RoomPlayer', 'GameSession', 'GameLogAction']) {
    tables[name] = db.prepare(`SELECT * FROM ${name}`).all().map((row) => truth.canonical(row)).sort();
  }
  const memory = [...games.values()].map((g) => truth.canonical({ id: g.id, roomId: g.roomId, hands: g.hands, played: g.played, trick: g.trick, current: g.current, wins: g.wins, seq: g.seq })).sort();
  return { tables, games: memory };
}

function recordState(after) {
  if (!truth.enabled) return null;
  const h = truth.hash(state());
  truth.write('state', { hash: h, after });
  return h;
}

function send(socket, name, data) {
  truth.write('send', { conn: socket.id, name, payload: [data] });
  socket.emit(name, data);
}

// 利用者からの知らせと要求：受け取ったもの（題材が扱わない名前も）は onAny で、返した返事は扱う名前ごとに真実の記録に書く
function recordReceived(socket) {
  socket.onAny((name, ...args) => {
    const request = args.length > 0 && typeof args[args.length - 1] === 'function';
    truth.write('recv', { conn: socket.id, name, payload: request ? args.slice(0, -1) : args, request });
  });
}

function on(socket, name, handler) {
  socket.on(name, (...args) => {
    const ack = args.length > 0 && typeof args[args.length - 1] === 'function' ? args.pop() : null;
    const reply = ack
      ? (...result) => {
          truth.write('reply', { conn: socket.id, name, payload: result });
          ack(...result);
        }
      : undefined;
    try {
      handler(args[0], reply, args);
    } finally {
      recordState(name);
    }
  });
}

function view(game, index) {
  const other = 1 - index;
  return {
    myTurnNumber: index + 1,
    myHands: game.hands[index].slice(),
    myPlayed: game.played[index].slice(),
    otherPlayed: game.played[other].slice(),
    cardNumber: game.deck.length,
    wins: game.wins.slice(),
    trick: game.trick,
  };
}

function snapshot(game) {
  return JSON.stringify({ deck: game.deck, hands: game.hands, played: game.played, trick: game.trick, current: game.current, wins: game.wins });
}

function log(game, type, playerIndex, changes) {
  db.prepare('INSERT INTO GameLogAction (gameSessionId, sequenceNumber, actionType, playerIndex, changesJson, stateSnapshotJson) VALUES (?, ?, ?, ?, ?, ?)')
    .run(game.id, game.seq, type, playerIndex, JSON.stringify(changes), snapshot(game));
  game.seq += 1;
}

function socketsOf(game) {
  return game.players.map((p) => io.sockets.sockets.get(p.socketId));
}

// 手番の制限時間：時間が来たら、手番の人のいちばん小さい札を出したことにする
function armTurnTimer(game) {
  if (game.turnTimer) {
    clearTimeout(game.turnTimer);
    truth.write('timer', { id: game.turnTimerId, action: 'clear' });
  }
  game.turnTimerId = `turn-${game.id}-${game.plays}`;
  truth.write('timer', { id: game.turnTimerId, action: 'set', delay_ms: TURN_MS });
  const id = game.turnTimerId;
  game.turnTimer = setTimeout(() => {
    truth.write('timer', { id, action: 'fire' });
    game.turnTimer = null;
    if (!games.has(game.roomId)) return;
    const index = game.current;
    const card = Math.min(...game.hands[index]);
    play(game, index, card, 'timeout_play');
    recordState('turn_timeout');
  }, TURN_MS);
}

function sendTurn(game) {
  const current = game.current;
  const sockets = socketsOf(game);
  if (sockets[current]) send(sockets[current], 'yourTurn', { now: view(game, current), choices: game.hands[current].slice(), kind: 'play_card', deadline: Date.now() + TURN_MS });
  const other = 1 - current;
  if (sockets[other]) send(sockets[other], 'anotherTurn', { now: view(game, other) });
  armTurnTimer(game);
}

function startGame(roomId) {
  const members = db.prepare('SELECT p.id, p.socketId FROM RoomPlayer rp JOIN Player p ON p.id = rp.playerId WHERE rp.roomId = ? ORDER BY p.rowid').all(roomId);
  if (members.length !== 2) return;
  const deck = [1, 1, 2, 2, 3, 3, 4, 4, 5, 5];
  for (let i = deck.length - 1; i > 0; i--) {
    const j = truth.randomInt(i + 1);
    [deck[i], deck[j]] = [deck[j], deck[i]];
  }
  truth.write('random', { source: 'deck', values: deck.slice() });
  const game = { id: truth.randomUuid(), roomId, players: members, deck, hands: [deck.splice(0, 3), deck.splice(0, 3)], played: [[], []], trick: 1, current: 0, wins: [0, 0], seq: 0, plays: 0, turnTimer: null, turnTimerId: null };
  games.set(roomId, game);
  db.prepare('UPDATE Room SET playing = 1 WHERE id = ?').run(roomId);
  db.prepare('INSERT INTO GameSession (id, roomId) VALUES (?, ?)').run(game.id, roomId);
  log(game, 'initial_draw', null, [{ type: 'DEAL', hands: game.hands }]);
  sendTurn(game);
}

// 勝負の結果の知らせ：少し遅れて二人に送る（キットの完了待ちの確かめに使う、アプリの中の非同期の処理）
function scheduleTrickSummary(game, trick, wins) {
  const id = `summary-${game.id}-${trick}`;
  truth.write('timer', { id, action: 'set', delay_ms: TRICK_SUMMARY_MS });
  setTimeout(() => {
    truth.write('timer', { id, action: 'fire' });
    for (const s of socketsOf(game)) {
      if (s) send(s, 'trickSummary', { trick, wins: wins.slice() });
    }
    recordState('trick_summary');
  }, TRICK_SUMMARY_MS);
}

function finishTrick(game) {
  const a = game.played[0][game.played[0].length - 1];
  const b = game.played[1][game.played[1].length - 1];
  if (a > b) game.wins[0] += 1;
  else if (b > a) game.wins[1] += 1;
  log(game, 'trick_end', null, [{ type: 'TRICK', trick: game.trick, cards: [a, b] }]);
  scheduleTrickSummary(game, game.trick, game.wins);
  game.trick += 1;
  if (game.trick > 3) {
    if (game.turnTimer) {
      clearTimeout(game.turnTimer);
      truth.write('timer', { id: game.turnTimerId, action: 'clear' });
      game.turnTimer = null;
    }
    const winner = game.wins[0] === game.wins[1] ? 'draw' : game.players[game.wins[0] > game.wins[1] ? 0 : 1].id;
    log(game, 'game_end', null, [{ type: 'END', winner }]);
    db.prepare('UPDATE GameSession SET endedAt = ?, winner = ? WHERE id = ?').run(Date.now(), winner, game.id);
    db.prepare('UPDATE Room SET playing = 0 WHERE id = ?').run(game.roomId);
    games.delete(game.roomId);
    for (const s of socketsOf(game)) {
      if (s) send(s, 'redirectToResult', { url: `/result?room=${game.roomId}` });
    }
    return;
  }
  sendTurn(game);
}

function play(game, index, card, type) {
  const at = game.hands[index].indexOf(card);
  if (at < 0) return false;
  game.hands[index].splice(at, 1);
  game.played[index].push(card);
  game.plays += 1;
  log(game, type, index, [{ type: 'PLAY', player: index, card }]);
  game.current = 1 - index;
  if (game.plays % 2 === 0) finishTrick(game);
  else sendTurn(game);
  return true;
}

io.on('connection', (socket) => {
  truth.write('connect', { conn: socket.id });
  recordReceived(socket);

  on(socket, 'registPlayer', (data, ack) => {
    const name = typeof data?.name === 'string' ? data.name.slice(0, 64) : '';
    if (!name) return ack && ack({ success: false });
    const token = truth.randomHex(16);
    truth.write('random', { source: 'token', values: [token] });
    db.prepare('INSERT OR REPLACE INTO Player (id, name, socketId, reconnectToken) VALUES (?, ?, ?, ?)').run(socket.id, name, socket.id, token);
    if (ack) ack({ playerId: socket.id, reconnectToken: token });
  });

  on(socket, 'createRoom', (data, ack) => {
    const player = db.prepare('SELECT id FROM Player WHERE id = ?').get(socket.id);
    if (!player) return ack && ack({ success: false });
    const roomId = 'room-' + truth.randomHex(6);
    truth.write('random', { source: 'room', values: [roomId] });
    const name = typeof data?.roomName === 'string' && data.roomName ? data.roomName.slice(0, 64) : roomId;
    db.prepare('INSERT INTO Room (id, name, ownerId) VALUES (?, ?, ?)').run(roomId, name, socket.id);
    if (ack) ack({ roomId, roomName: name });
  });

  on(socket, 'joinRoom', (roomId, ack) => {
    const room = typeof roomId === 'string' ? db.prepare('SELECT id, playing FROM Room WHERE id = ?').get(roomId) : undefined;
    const player = db.prepare('SELECT id FROM Player WHERE id = ?').get(socket.id);
    const count = room ? db.prepare('SELECT COUNT(*) AS n FROM RoomPlayer WHERE roomId = ?').get(roomId).n : 0;
    if (!room || !player || room.playing || count >= 2) return ack && ack({ success: false });
    db.prepare('INSERT OR IGNORE INTO RoomPlayer (roomId, playerId) VALUES (?, ?)').run(roomId, socket.id);
    socket.join(roomId);
    if (ack) ack({ success: true, roomId });
  });

  on(socket, 'showRooms', (_data, ack) => {
    const rooms = db.prepare('SELECT r.id, r.name, COUNT(rp.playerId) AS players FROM Room r LEFT JOIN RoomPlayer rp ON rp.roomId = r.id GROUP BY r.id').all();
    if (ack) ack({ rooms });
  });

  on(socket, 'ready', (data) => {
    const roomId = typeof data?.roomId === 'string' ? data.roomId : '';
    const member = db.prepare('SELECT 1 FROM RoomPlayer WHERE roomId = ? AND playerId = ?').get(roomId, socket.id);
    if (!member || games.has(roomId)) return;
    socket.data.ready = roomId;
    const readyCount = [...io.sockets.sockets.values()].filter((s) => s.data.ready === roomId).length;
    if (readyCount === 2) startGame(roomId);
  });

  on(socket, 'playerChoice', (data) => {
    const game = games.get(data?.roomId);
    if (!game) return;
    const index = game.players.findIndex((p) => p.socketId === socket.id);
    if (index !== game.current || typeof data.choice !== 'number') return;
    play(game, index, data.choice, 'play_card');
  });

  socket.on('disconnect', (reason) => {
    truth.write('disconnect', { conn: socket.id, reason });
    delete socket.data.ready;
  });
});

process.on('uncaughtException', (error) => {
  truth.write('error', { message: String(error && error.stack ? error.stack.split('\n')[0] : error) });
  process.exit(1);
});

// キットの制御の口（KIT_CONTROL_PORT があるときだけ。記録用のプロキシは転送しない）
const KIT_CONTROL_PORT = Number(process.env.KIT_CONTROL_PORT || 0);
if (KIT_CONTROL_PORT > 0) {
  const readBody = (req) => new Promise((resolve) => {
    let body = '';
    req.on('data', (chunk) => { body += chunk; });
    req.on('end', () => {
      try { resolve(body ? JSON.parse(body) : {}); } catch { resolve({}); }
    });
  });
  http.createServer(async (req, res) => {
    const reply = (status, body) => {
      res.writeHead(status, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(body));
    };
    const body = await readBody(req);
    if (req.method === 'GET' && req.url === '/kit/state') {
      return reply(200, { hash: recordState('kit_state') });
    }
    if (req.method === 'POST' && req.url === '/kit/unknown') {
      const target = io.sockets.sockets.get(body.conn);
      if (!target) return reply(404, { error: 'no such connection' });
      // Socket.IO の決まりにない種類（9）のパケットと、添付を待っていないときのバイナリ
      truth.write('fault', { name: 'unknown', detail: { conn: body.conn } });
      target.conn.sendPacket('message', '9' + JSON.stringify({ kit: 'unknown' }));
      target.conn.sendPacket('message', Buffer.from([0xff, 0x00, 0x7f]));
      return reply(200, { sent: 2 });
    }
    if (req.method === 'POST' && req.url === '/kit/hang') {
      const ms = Math.min(Number(body.ms || 3000), 60000);
      truth.write('fault', { name: 'hang', detail: { ms } });
      reply(200, { hang_ms: ms });
      // 時計は差し替えられていることがあるので、本物の単調な時計で測る
      const until = process.hrtime.bigint() + BigInt(ms) * 1000000n;
      setImmediate(() => { while (process.hrtime.bigint() < until) { /* イベントループを止める */ } });
      return undefined;
    }
    if (req.method === 'POST' && req.url === '/kit/crash') {
      truth.write('fault', { name: 'crash', detail: {} });
      reply(200, { crashing: true });
      setImmediate(() => {
        truth.write('error', { message: 'kit crash' });
        process.exit(1);
      });
      return undefined;
    }
    return reply(404, { error: 'unknown kit endpoint' });
  }).listen(KIT_CONTROL_PORT);
}

server.listen(PORT, () => {
  truth.write('start', { pid: process.pid });
  recordState('start');
  console.log(`card game listening on ${PORT}`);
});
