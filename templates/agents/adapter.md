<!-- custos:section adapter -->
### custos のアダプタ（アプリの中の部品）を書くとき

テスト用API（`/__verify/*`）やテスト用ビルドに触れる前に、アダプタの指示書を読んでください。

- 指示書：`{{adapter_guide}}`
- 書くのは、アプリの中の部品（テスト用API と、テスト用ビルドの切り替え）だけ。ドライバ、検証用リポジトリの設定、custos のファイルは書き換えない。

実装の要点：

1. テスト用ビルド（ビルドの切り替え）で、かつ明示して有効にしたとき（環境変数など）だけ、公開の口とは別の管理用の口（既定は 127.0.0.1）で待ち受ける。本番用ビルドでは `/__verify/*` が 404 になる。
2. `GET /__verify/capabilities` で、動く能力だけを宣言する（`{"protocol_version": "0.1", "role": "server", "implementation": "<名前>", "capabilities": {"settle": "1.0", …}, "faults": […]}`）。
3. `POST /__verify/settle`（`quiet_ms`、`timeout_ms`）は、ほかの処理中の要求と裏の仕事が空になり、静かな時間が続くまで待つ。待てたら 200 `{"settled": true, "waited_ms": …}`、時間切れは 504 と残っていたもの。
4. `clock`・`seed`・`reset`・`faults` は、動かせるものだけを実装して宣言する。壊れた本文には 400、知らない `/__verify/*` には 404。
5. アプリのテストに、本番用ビルドで 404、有効にしなければ口が開かない、宣言した能力が動く、の3つを置く。

確かめ方（上から順に。前の段が通ってから次へ）：

1. アプリのテスト。
2. `custos testapi check --url http://127.0.0.1:<管理用の口> --public-url <テスト用ビルドの公開の口> --prod-url <本番用ビルドの公開の口>`（T-1〜T-6 がすべて合格）。
3. アプリに合うドライバがあれば：`custos config check` → `custos up --build test` → `custos conformance --item A-1,A-5,B-2,B-3,D-3,E-5` → `custos conformance --stage 0`。
4. 状況は `custos dashboard`（http://127.0.0.1:8765/）か `custos results list` で見る。

落ちたら、直すのはアプリの側。検査、キット、検証用リポジトリの設定を変えて通さない。custos の誤りだと考えるときは、結果のディレクトリの場所を添えて人間に伝える。
