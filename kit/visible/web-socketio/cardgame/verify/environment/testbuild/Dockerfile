# テスト用ビルド（設計書 第14.6節、第14.9節）。本番用ビルドのイメージの上に、テスト用APIを重ねる。アプリのリポジトリは変えない。
ARG APP_IMAGE
FROM ${APP_IMAGE}
USER root
COPY testapi/ /opt/verify-testapi/
RUN cd /opt/verify-testapi && npm ci --omit=dev --no-audit --no-fund --ignore-scripts \
 && chmod -R a+rX /opt/verify-testapi
COPY app/faults.js /opt/verify-faults/faults.js
COPY app/activation.json /opt/verify-testapi/activation.json
USER node
ENV NODE_OPTIONS="--require /opt/verify-testapi/index.js"
