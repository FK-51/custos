'use strict';

// 参照アプリの異常の定義（テスト用API の /__verify/faults で切り替える。カナリアと適合テスト D の陽性確認に使う）
module.exports = {
  faults: {
    'another-turn-dropped': {
      description: '手番でない側への anotherTurn を送らない',
      reportsHits: true,
      patches: {
        'socket.io/dist/index.js': (exports, fault) => {
          const Socket = exports.Socket;
          if (!Socket || Socket.prototype.__custosFaultWrapped) return undefined;
          const original = Socket.prototype.emit;
          Socket.prototype.emit = function emit(event, ...args) {
            if (fault.enabled() && event === 'anotherTurn') {
              fault.hit();
              return true;
            }
            return original.call(this, event, ...args);
          };
          Socket.prototype.__custosFaultWrapped = true;
          return undefined;
        },
      },
    },
  },
  reset() {},
};
