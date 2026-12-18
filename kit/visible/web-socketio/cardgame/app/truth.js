'use strict';

// 真実の記録（kit/spec/truth-log.md）。KIT_TRUTH_PATH があるときだけ書く。1件ずつ同期して追記する。
const fs = require('node:fs');
const crypto = require('node:crypto');

const file = process.env.KIT_TRUTH_PATH || '';
// 通し番号は、起動し直しても記録のファイルの続きから（キットは「この番号より後」で読む）
let seq = 0;
if (file && fs.existsSync(file)) {
  seq = fs.readFileSync(file, 'utf8').split('\n').filter((line) => line.length > 0).length;
}
// 時計を差し替えられても、書いた時刻は本物の時計で残す
const realNow = Date.now.bind(Date);
const realDateNow = (() => {
  const start = realNow();
  const startHr = process.hrtime.bigint();
  return () => start + Number((process.hrtime.bigint() - startHr) / 1000000n);
})();

function write(kind, fields) {
  if (!file) return;
  seq += 1;
  const line = JSON.stringify(Object.assign({ seq, t: realDateNow(), kind }, fields || {}));
  fs.appendFileSync(file, line + '\n');
}

// キーの順をそろえた JSON（状態のハッシュ用）
function canonical(value) {
  if (value === null || typeof value !== 'object') return JSON.stringify(value);
  if (Array.isArray(value)) return '[' + value.map(canonical).join(',') + ']';
  return '{' + Object.keys(value).sort().map((k) => JSON.stringify(k) + ':' + canonical(value[k])).join(',') + '}';
}

function hash(value) {
  return crypto.createHash('sha256').update(canonical(value)).digest('hex');
}

// 乱数：KIT_SEED があれば、その種で決まる乱数（本番との一致の確かめで、本番用ビルドとテスト用ビルドに同じ対局をさせる）。なければ crypto
const kitSeed = process.env.KIT_SEED || '';
let stateA = 0;
if (kitSeed) {
  const h = crypto.createHash('sha256').update(kitSeed).digest();
  stateA = h.readUInt32LE(0) || 1;
}
function nextUint32() {
  // xorshift32
  stateA ^= stateA << 13; stateA >>>= 0;
  stateA ^= stateA >>> 17;
  stateA ^= stateA << 5; stateA >>>= 0;
  return stateA;
}
function randomInt(max) {
  return kitSeed ? nextUint32() % max : crypto.randomInt(max);
}
function randomHex(bytes) {
  if (!kitSeed) return crypto.randomBytes(bytes).toString('hex');
  let out = '';
  for (let i = 0; i < bytes; i++) out += (nextUint32() & 0xff).toString(16).padStart(2, '0');
  return out;
}
function randomUuid() {
  if (!kitSeed) return crypto.randomUUID();
  const h = randomHex(16);
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

module.exports = { enabled: !!file, write, hash, canonical, randomInt, randomHex, randomUuid };
