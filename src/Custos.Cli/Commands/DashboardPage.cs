namespace Custos.Cli.Commands;

/// <summary>custos dashboard の画面（1枚の HTML。外のファイルもネットワークも使わない）。</summary>
public static class DashboardPage
{
    /// <summary>画面。</summary>
    public const string Html = """
<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>custos — 検証の状況</title>
<style>
:root {
  color-scheme: light dark;
  --bg: #f6f5f2; --panel: #ffffff; --line: #e4e1da; --text: #23211d; --muted: #77726a; --soft: #efede8;
  --accent: #3a5f8a; --pass: #2f7a52; --pass-bg: #e3f1e8; --fail: #b23a3a; --fail-bg: #f7e3e1;
  --warn: #9a6a12; --warn-bg: #f6ecd6; --run: #3a5f8a; --run-bg: #e2eaf4; --na: #77726a; --na-bg: #ecebe7;
  --mono: ui-monospace, "SF Mono", Menlo, Consolas, monospace;
}
@media (prefers-color-scheme: dark) {
  :root {
    --bg: #161514; --panel: #1f1e1c; --line: #34322e; --text: #e8e5df; --muted: #9a958c; --soft: #2a2926;
    --accent: #8fb0d6; --pass: #7cc49a; --pass-bg: #1f3328; --fail: #ee8a84; --fail-bg: #3d2322;
    --warn: #e2b862; --warn-bg: #3a2f1a; --run: #8fb0d6; --run-bg: #1f2b3a; --na: #9a958c; --na-bg: #2a2926;
  }
}
* { box-sizing: border-box; }
body { margin: 0; background: var(--bg); color: var(--text); font: 14px/1.55 -apple-system, "Hiragino Sans", "Noto Sans JP", "Segoe UI", sans-serif; }
header { display: flex; align-items: baseline; gap: 16px; padding: 18px 28px 14px; border-bottom: 1px solid var(--line); background: var(--panel); position: sticky; top: 0; z-index: 2; }
header h1 { margin: 0; font-size: 17px; font-weight: 600; letter-spacing: .02em; }
header .app { color: var(--muted); }
header .spacer { flex: 1; }
header .updated { color: var(--muted); font-size: 12px; font-variant-numeric: tabular-nums; }
button { font: inherit; color: var(--text); background: var(--soft); border: 1px solid var(--line); border-radius: 6px; padding: 4px 10px; cursor: pointer; }
button:hover { border-color: var(--accent); }
main { padding: 20px 28px 40px; display: grid; gap: 20px; }
.cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 14px; }
.card { background: var(--panel); border: 1px solid var(--line); border-radius: 10px; padding: 14px 16px; min-height: 104px; }
.card h2 { margin: 0 0 8px; font-size: 12px; font-weight: 600; color: var(--muted); letter-spacing: .04em; }
.card .big { font-size: 26px; font-weight: 600; font-variant-numeric: tabular-nums; line-height: 1.2; }
.card .sub { color: var(--muted); font-size: 12px; margin-top: 4px; }
.dots { display: flex; gap: 6px; flex-wrap: wrap; margin-top: 6px; }
.dot { font: 600 11px var(--mono); padding: 3px 7px; border-radius: 5px; }
.split { display: grid; grid-template-columns: minmax(340px, 5fr) 7fr; gap: 20px; align-items: start; }
@media (max-width: 1000px) { .split { grid-template-columns: 1fr; } }
.panel { background: var(--panel); border: 1px solid var(--line); border-radius: 10px; overflow: hidden; }
.panel > .head { display: flex; align-items: center; gap: 10px; padding: 12px 16px; border-bottom: 1px solid var(--line); }
.panel > .head h2 { margin: 0; font-size: 14px; font-weight: 600; }
.chips { display: flex; gap: 6px; flex-wrap: wrap; padding: 10px 16px; border-bottom: 1px solid var(--line); }
.chip { font-size: 12px; padding: 2px 9px; border-radius: 999px; border: 1px solid var(--line); background: transparent; color: var(--muted); }
.chip.on { background: var(--text); color: var(--panel); border-color: var(--text); }
.runs { max-height: 70vh; overflow: auto; }
.run { display: grid; grid-template-columns: 52px 1fr auto; gap: 2px 10px; padding: 9px 16px; border-bottom: 1px solid var(--line); cursor: pointer; }
.run:hover { background: var(--soft); }
.run.sel { background: var(--soft); box-shadow: inset 3px 0 0 var(--accent); }
.run .num { color: var(--muted); font: 12px var(--mono); padding-top: 2px; }
.run .kind { font-weight: 600; }
.run .meta { grid-column: 2 / 4; color: var(--muted); font-size: 12px; }
.pill { display: inline-block; font-size: 11px; font-weight: 600; padding: 1px 8px; border-radius: 999px; white-space: nowrap; }
.s-passed, .s-pass { color: var(--pass); background: var(--pass-bg); }
.s-failed, .s-fail, .s-error { color: var(--fail); background: var(--fail-bg); }
.s-incomplete, .s-stale, .s-aborted, .s-skipped, .s-unrunnable, .s-unsupported { color: var(--warn); background: var(--warn-bg); }
.s-running { color: var(--run); background: var(--run-bg); }
.s-not_applicable, .s-na, .s-unknown { color: var(--na); background: var(--na-bg); }
.running-mark::before { content: ""; display: inline-block; width: 7px; height: 7px; border-radius: 50%; background: var(--run); margin-right: 6px; animation: pulse 1.2s ease-in-out infinite; vertical-align: 1px; }
@keyframes pulse { 50% { opacity: .25; } }
.detail { padding: 16px; }
.detail h3 { margin: 0 0 2px; font-size: 18px; font-weight: 600; }
.kv { display: grid; grid-template-columns: max-content 1fr; gap: 3px 14px; margin: 10px 0 14px; font-size: 12px; }
.kv dt { color: var(--muted); }
.kv dd { margin: 0; font-family: var(--mono); overflow-wrap: anywhere; }
.tabs { display: flex; gap: 2px; border-bottom: 1px solid var(--line); margin: 6px -16px 0; padding: 0 16px; }
.tab { border: 0; background: transparent; border-bottom: 2px solid transparent; border-radius: 0; padding: 8px 12px; color: var(--muted); }
.tab.on { color: var(--text); border-bottom-color: var(--accent); }
table { width: 100%; border-collapse: collapse; font-size: 13px; }
th, td { text-align: left; vertical-align: top; padding: 7px 8px; border-bottom: 1px solid var(--line); }
th { color: var(--muted); font-weight: 600; font-size: 12px; white-space: nowrap; }
.note { color: var(--warn); }
td.id { font: 600 12px var(--mono); white-space: nowrap; }
td.why { color: var(--muted); }
pre { margin: 0; padding: 12px; background: var(--soft); border-radius: 8px; font: 12px/1.5 var(--mono); overflow: auto; max-height: 60vh; white-space: pre-wrap; overflow-wrap: anywhere; }
.md h1, .md h2, .md h3 { font-size: 15px; margin: 14px 0 6px; }
.md p, .md ul { margin: 6px 0; }
.md code { font: 12px var(--mono); background: var(--soft); padding: 0 4px; border-radius: 4px; }
.files a { display: block; font: 12px var(--mono); color: var(--accent); text-decoration: none; padding: 3px 0; cursor: pointer; }
.files a span { color: var(--muted); }
.empty { color: var(--muted); padding: 28px 16px; text-align: center; }
.warnline { margin: 10px 0; padding: 8px 12px; border-radius: 8px; background: var(--warn-bg); color: var(--warn); font-size: 12px; }
#adapter:empty, #chain:empty { display: none; }
.paths { color: var(--muted); font: 11px var(--mono); display: grid; gap: 2px; }
</style>
</head>
<body>
<header>
  <h1>custos 検証の状況</h1>
  <span class="app" id="app">—</span>
  <span class="spacer"></span>
  <span class="updated" id="updated"></span>
  <button id="verify" title="結果の連鎖とハッシュを確かめる（custos results verify）">改ざんの検査</button>
</header>
<main>
  <section class="cards" id="cards"></section>
  <div id="adapter"></div>
  <div id="chain"></div>
  <section class="split">
    <div class="panel">
      <div class="head"><h2>実行</h2><span class="pill s-na" id="total">0</span></div>
      <div class="chips" id="kinds"></div>
      <div class="runs" id="runs"><div class="empty">読み込み中…</div></div>
    </div>
    <div class="panel"><div class="detail" id="detail"><div class="empty">左の一覧から実行を選んでください</div></div></div>
  </section>
  <section class="paths" id="paths"></section>
</main>
<script>
const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const statusLabel = { passed: "合格", failed: "不合格", running: "実行中", stale: "止まった疑い", incomplete: "未完", aborted: "中断", error: "エラー",
  pass: "合格", fail: "不合格", skipped: "実行できず", not_applicable: "対象外", unrunnable: "実行できず", unsupported: "非対応" };
const pill = (s) => `<span class="pill s-${esc(s)} ${s === "running" ? "running-mark" : ""}">${esc(statusLabel[s] ?? s)}</span>`;
const fmtTime = (iso) => iso ? new Date(iso).toLocaleString("ja-JP", { month: "numeric", day: "numeric", hour: "2-digit", minute: "2-digit", second: "2-digit" }) : "—";
const fmtDur = (sec) => sec == null ? "—" : sec < 60 ? `${sec.toFixed(1)} 秒` : sec < 3600 ? `${Math.floor(sec / 60)} 分 ${Math.round(sec % 60)} 秒` : `${Math.floor(sec / 3600)} 時間 ${Math.round((sec % 3600) / 60)} 分`;
const ago = (iso) => { if (!iso) return ""; const s = (Date.now() - new Date(iso)) / 1000; return s < 60 ? `${Math.round(s)} 秒前` : s < 3600 ? `${Math.round(s / 60)} 分前` : s < 86400 ? `${Math.round(s / 3600)} 時間前` : `${Math.round(s / 86400)} 日前`; };
async function get(path) { const r = await fetch(path, { cache: "no-store" }); if (!r.ok) throw new Error((await r.json().catch(() => ({}))).error || r.status); return r.json(); }

let ticks = 0, kind = "", selected = null, tab = "result", detailCache = null, registry = null;

function md(text) {
  const lines = esc(text).split("\n"); let html = "", inTable = false, inList = false;
  const inline = (s) => s.replace(/\*\*(.+?)\*\*/g, "<b>$1</b>").replace(/`([^`]+)`/g, "<code>$1</code>");
  for (const line of lines) {
    if (/^\|/.test(line)) {
      if (/^\|[\s:|-]+\|$/.test(line)) continue;
      const cells = line.replace(/^\||\|$/g, "").split(/(?<!\\)\|/).map((c) => inline(c.trim().replace(/\\\|/g, "|")));
      html += (inTable ? "" : "<table>") + "<tr>" + cells.map((c) => `<td>${c}</td>`).join("") + "</tr>"; inTable = true; continue;
    }
    if (inTable) { html += "</table>"; inTable = false; }
    if (/^- /.test(line)) { html += (inList ? "" : "<ul>") + `<li>${inline(line.slice(2))}</li>`; inList = true; continue; }
    if (inList) { html += "</ul>"; inList = false; }
    const h = line.match(/^(#{1,3}) (.*)/);
    if (h) html += `<h${h[1].length}>${inline(h[2])}</h${h[1].length}>`; else if (line.trim()) html += `<p>${inline(line)}</p>`;
  }
  return html + (inTable ? "</table>" : "") + (inList ? "</ul>" : "");
}

function renderCards(o) {
  const cards = [];
  const m = o.maturity;
  cards.push(`<div class="card"><h2>成熟度（最新の適合テスト）</h2>${m ? `<div class="big">レベル ${esc(m.level)}</div><div class="sub">${esc(m.reason ?? "")}${m.required ? `・必要なレベル ${esc(m.required)}` : ""}</div>` : `<div class="big">—</div><div class="sub">適合テスト（custos conformance）をまだ回していません</div>`}</div>`);
  const c = o.conformance;
  cards.push(`<div class="card"><h2>適合テスト</h2>${c ? `<div>${pill(c.status)}</div><div class="sub">${esc(c.headline ?? "")}</div><div class="sub">${esc(c.id)}・${ago(c.started_at)}</div>` : `<div class="big">—</div><div class="sub">検証環境の上で回すもの（ドライバが要る）</div>`}</div>`);
  const t = o.testapi;
  cards.push(`<div class="card"><h2>テスト用API の自己検査</h2>${t ? `<div>${pill(t.status)}</div><div class="dots">${(o.testapi_items ?? []).map((i) => `<span class="dot s-${esc(i.status)}" title="${esc(i.title)}：${esc(i.detail)}">${esc(i.id)}</span>`).join("")}</div><div class="sub">${esc(t.id)}・${ago(t.started_at)}</div>` : `<div class="big">—</div><div class="sub">custos testapi check で回す</div>`}</div>`);
  const running = o.running ?? [];
  cards.push(`<div class="card"><h2>実行中</h2><div class="big">${running.length}</div>${running.map((r) => `<div class="sub ${r.status === "running" ? "running-mark" : ""}">${esc(r.kind)}（${esc(r.id)}）${r.status === "stale" ? "・止まった疑い" : `・${fmtDur(r.duration_seconds)}`}</div>`).join("") || `<div class="sub">なし</div>`}</div>`);
  cards.push(`<div class="card"><h2>バグの登録簿</h2>${registry?.exists ? `<div class="big">${registry.open}<span class="sub"> 件 残り</span></div><div class="sub">直したもの ${registry.fixed}・合計 ${registry.total}</div>` : `<div class="big">—</div><div class="sub">登録簿はまだありません</div>`}</div>`);
  $("cards").innerHTML = cards.join("");
}

function renderKinds(o) {
  const all = [{ kind: "", count: o.total }].concat(o.kinds ?? []);
  $("kinds").innerHTML = all.map((k) => `<button class="chip ${k.kind === kind ? "on" : ""}" data-kind="${esc(k.kind)}">${esc(k.kind || "すべて")} ${k.count}</button>`).join("");
  $("kinds").querySelectorAll("button").forEach((b) => b.onclick = () => { kind = b.dataset.kind; refresh(); });
}

function renderRuns(runs) {
  if (!runs.length) { $("runs").innerHTML = `<div class="empty">実行はまだありません</div>`; return; }
  $("runs").innerHTML = runs.map((r) => `<div class="run ${r.id === selected ? "sel" : ""}" data-id="${esc(r.id)}">
    <div class="num">#${r.number}</div><div class="kind">${esc(r.kind)}</div><div>${pill(r.status)}</div>
    <div class="meta">${fmtTime(r.started_at)}・${fmtDur(r.duration_seconds)}${r.headline ? `・${esc(r.headline)}` : ""}${r.note ? `<div class="note">${esc(r.note)}</div>` : ""}</div></div>`).join("");
  $("runs").querySelectorAll(".run").forEach((el) => el.onclick = () => { selected = el.dataset.id; tab = "result"; loadDetail(); renderRuns(runs); });
}

function resultTable(d) {
  if (d.testapi) return `<table><tr><th>検査</th><th>結果</th><th>内容</th></tr>${d.testapi.map((i) => `<tr><td class="id">${esc(i.id)}</td><td>${pill(i.status)}</td><td>${esc(i.title)}<div class="why">${esc(i.detail)}</div></td></tr>`).join("")}</table>`;
  if (d.conformance) return `<table><tr><th>項目</th><th>結果</th><th>内容</th><th>時間</th></tr>${d.conformance.map((i) => `<tr><td class="id">${esc(i.id)}</td><td>${pill(i.verdict)}</td><td>${esc(i.title ?? "")} <span class="pill s-na">${esc(i.kind === "required" ? "必須" : "能力")}</span><div class="why">${esc(i.summary ?? "")}</div></td><td class="why">${i.duration_seconds != null ? fmtDur(i.duration_seconds) : ""}</td></tr>`).join("")}</table>`;
  if (d.findings) return `<table><tr><th>所見</th><th>内容</th></tr>${d.findings.map((f) => `<tr><td class="id">${esc(f.judge ?? f.kind ?? f.id ?? "")}</td><td>${esc(f.title ?? f.summary ?? f.message ?? JSON.stringify(f))}</td></tr>`).join("")}</table>${d.findings_total > d.findings.length ? `<div class="sub">ほか ${d.findings_total - d.findings.length} 件</div>` : ""}`;
  return `<div class="empty">この実行には、画面で読み解ける結果がありません。「レポート」か「ファイル」を見てください</div>`;
}

function renderDetail() {
  const d = detailCache; if (!d) return;
  const labels = Object.entries(d.labels ?? {}).map(([k, v]) => `<dt>${esc(k)}</dt><dd>${esc(v)}</dd>`).join("");
  const warn = d.status === "stale" ? `<div class="warnline">封をしないまま ${ago(d.last_activity)} から書き込みがありません。前のプロセスが落ちた可能性があります（custos results close --id ${esc(d.id)} --reason … で閉じる）</div>` : "";
  let body = "";
  if (tab === "result") body = resultTable(d);
  if (tab === "report") body = d.markdown ? `<div class="md">${md(d.markdown)}</div>` : `<div class="empty">Markdown のレポートはありません</div>`;
  if (tab === "files") body = `<div class="files">${d.files.map((f) => `<a data-path="${esc(f.path)}">${esc(f.path)} <span>${f.size.toLocaleString()} B</span></a>`).join("")}</div><div id="file" style="margin-top:10px"></div>`;
  $("detail").innerHTML = `<h3>${esc(d.kind)} <span class="sub">#${d.number}</span> ${pill(d.status)}</h3>
    <dl class="kv"><dt>ID</dt><dd>${esc(d.id)}</dd><dt>開始</dt><dd>${fmtTime(d.started_at)}</dd><dt>終了</dt><dd>${fmtTime(d.finished_at)}（${fmtDur(d.duration_seconds)}）</dd>
    <dt>最後の書き込み</dt><dd>${fmtTime(d.last_activity)}</dd><dt>封</dt><dd>${d.sealed ? "済み（連鎖に追加）" : "まだ"}</dd>${labels}
    <dt>設定の版</dt><dd>${esc((d.config_hash ?? "—").slice(0, 16))}</dd><dt>判定器の版</dt><dd>${esc((d.judge_hash ?? "").slice(0, 16))}</dd></dl>${warn}
    <div class="tabs"><button class="tab ${tab === "result" ? "on" : ""}" data-tab="result">結果</button><button class="tab ${tab === "report" ? "on" : ""}" data-tab="report">レポート</button><button class="tab ${tab === "files" ? "on" : ""}" data-tab="files">ファイル ${d.files.length}</button></div>
    <div style="padding-top:12px">${body}</div>`;
  $("detail").querySelectorAll(".tab").forEach((b) => b.onclick = () => { tab = b.dataset.tab; renderDetail(); });
  $("detail").querySelectorAll(".files a").forEach((a) => a.onclick = async () => {
    const f = await get(`/api/runs/${encodeURIComponent(d.id)}/file?path=${encodeURIComponent(a.dataset.path)}`);
    $("file").innerHTML = f.binary ? `<div class="empty">文字でないファイルです（${f.size} B）</div>` : `<pre>${esc(f.text)}${f.truncated ? "\n…（先頭だけ）" : ""}</pre>`;
  });
}

async function loadDetail() {
  if (!selected) return;
  try { detailCache = await get(`/api/runs/${encodeURIComponent(selected)}`); renderDetail(); }
  catch (e) { $("detail").innerHTML = `<div class="empty">読めませんでした：${esc(e.message)}</div>`; }
}

async function refresh() {
  try {
    const [o, runs] = await Promise.all([get("/api/overview"), get(`/api/runs?kind=${encodeURIComponent(kind)}`)]);
    if (!registry || (++ticks % 5) === 0) registry = await get("/api/registry").catch(() => null);
    const a = o.app ?? {};
    $("app").textContent = a.name ? `${a.name}・アダプタ ${a.adapter}・テスト用API ${a.test_api}` : (a.error ? `設定が読めません：${a.error}` : "");
    $("updated").textContent = `更新 ${new Date().toLocaleTimeString("ja-JP")}`;
    $("adapter").innerHTML = a.name && a.adapter_available === false
      ? `<div class="warnline">アダプタ ${esc(a.adapter)} は custos にまだありません（使えるもの：${esc((a.adapters ?? []).join("、"))}）。検証環境の上の検査（up、conformance、stage1 など）は回らず、テスト用API の自己検査（testapi check）だけが回ります</div>` : "";
    $("total").textContent = o.total;
    renderCards(o); renderKinds(o); renderRuns(runs);
    if (!selected && runs.length) { selected = runs[0].id; loadDetail(); }
    else if (detailCache && detailCache.id === selected && (detailCache.status === "running" || runs.some((r) => r.id === selected && r.status !== detailCache.status))) loadDetail();
    const w = o.workspace ?? {};
    $("paths").innerHTML = `<div>検証用リポジトリ ${esc(w.verify_repo)}</div><div>データ ${esc(w.data_dir)}</div><div>対象アプリ ${esc(w.app_repo)}</div><div>フレームワーク ${esc(w.framework_repo)}</div>`;
  } catch (e) { $("updated").textContent = `読めません：${e.message}`; }
}

$("verify").onclick = async () => {
  $("chain").innerHTML = `<div class="warnline">確かめています…</div>`;
  const v = await get("/api/verify");
  $("chain").innerHTML = v.ok ? `<div class="warnline" style="background:var(--pass-bg);color:var(--pass)">結果の連鎖とハッシュに問題はありません（${fmtTime(v.checked_at)}）</div>`
    : `<div class="warnline" style="background:var(--fail-bg);color:var(--fail)">改ざんの疑い ${v.problems.length} 件：${v.problems.map(esc).join("、")}</div>`;
};
refresh();
setInterval(refresh, 2000);
</script>
</body>
</html>
""";
}
