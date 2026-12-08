# AI用サンドボックス（設計書 第12.6節）。対象アプリの複製だけを /workspace に見せる。
# 判定器、検証設定、通信の記録、結果、DBは入れない。
# 役割ごとのエージェント（Claude Code、Codex CLI、Gemini CLI）は非対話モードで、フレームワークが docker exec で起動する。
# 入れるエージェントは AGENTS（カンマ区切り。agents.yaml で役に割り当てたもの）で選ぶ。フレームワークが --build-arg で渡す。
# 探索・攻撃役がアプリと話すための Socket.IO のクライアント（アプリと同じ版）を /opt/tools に置く。
# 版はすべて固定する（段階0の指示書 制約10）。外部への通信はイメージを作るときだけで、実行時は出口のプロキシ（許可した宛先だけ）を通る。
ARG BASE
FROM ${BASE}
ARG AGENTS=claude-code
ARG CLAUDE_CODE_VERSION=2.1.331
ARG CODEX_VERSION=0.174.0
ARG GEMINI_CLI_VERSION=0.71.1
ARG SOCKET_IO_CLIENT_VERSION=4.8.3
RUN apt-get update && apt-get install -y --no-install-recommends git ca-certificates procps && rm -rf /var/lib/apt/lists/*
RUN set -e; pkgs=""; \
    case ",${AGENTS}," in *,claude-code,*) pkgs="$pkgs @anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}";; esac; \
    case ",${AGENTS}," in *,codex,*) pkgs="$pkgs @openai/codex@${CODEX_VERSION}";; esac; \
    case ",${AGENTS}," in *,gemini-cli,*) pkgs="$pkgs @google/gemini-cli@${GEMINI_CLI_VERSION}";; esac; \
    if [ -n "$pkgs" ]; then npm install -g --no-audit --no-fund $pkgs; fi
RUN mkdir -p /opt/tools && cd /opt/tools && npm init -y >/dev/null \
 && npm install --no-audit --no-fund --save-exact "socket.io-client@${SOCKET_IO_CLIENT_VERSION}" \
 && chmod -R a+rX /opt/tools
ENV NODE_PATH=/opt/tools/node_modules
USER node
WORKDIR /workspace
