// FastDesk アンカー算出 / スリーブ算出 — the screen around aiwa's engine (engine/anchor.js, unchanged).
// The engine reads the drawing PDF and counts; this page shows the result, lets the user correct it
// (exclude / change kind / add) and learns from corrections like aiwa does. Samples are kept by
// FastDesk on this PC (no server). Messages to FastDesk: window.chrome.webview.postMessage.
(function () {
  'use strict';
  var BOX = '四角の中の記号';
  var host = window.chrome && window.chrome.webview;
  function post(m) { if (host) host.postMessage(m); }

  // ------------------------------------------------------------------ strings
  var T = {
    ko: {
      anchor: '앙카 산출', sleeve: '스리브 산출', page: '페이지', recount: '다시 세기', copy: '표 복사', print: '인쇄',
      place: '캔버스에 결과 놓기', kind: '종류', count: '수량', total: '합계', extra: '앙카가 아닌 기호 (합계 제외)',
      loading: 'PDF를 읽는 중…', counting: '{0}쪽의 기호를 세는 중…', none: '앙카볼트 범례와 통심(X0·Y0 …)이 있는 페이지를 찾지 못했습니다.\n(CAD에서 만든 PDF만 됩니다. 스캔·인쇄한 PDF는 읽을 수 없습니다)',
      noneSleeve: '배관 스리브 범례(配管スリーブ凡例)나 스리브 글자와 통심이 있는 페이지를 찾지 못했습니다.\n(CAD에서 만든 PDF만 됩니다)',
      cant: '셀 수 없습니다: ', cantOpen: 'PDF를 읽을 수 없습니다: ', notAnchor: '앙카가 아님 (빼기)', notSleeve: '스리브가 아님 (빼기)', addHere: '여기에 추가',
      tapHint: '동그라미를 누르면 빼기·종류 변경, 빈 곳을 누르면 추가합니다. 휠: 확대/축소 · 끌기: 이동',
      learned: '견본으로 등록했습니다. 같은 모양의 기호는 다음부터 이 내용으로 셉니다.', learnedNeg: '견본으로 등록했습니다 (앙카 아님). 같은 모양 {0}개도 빠졌습니다.',
      onlyHere: '기호의 선을 꺼낼 수 없어 이 도면만 고쳤습니다 (견본으로 쓰지 않음).', likeLegend: '범례 기호와 같은 모양이라 견본으로 쓰지 않고 이 도면만 고쳤습니다.',
      addedOnly: '그 자리에 기호의 선이 없어 이 도면만 추가했습니다 (견본으로 쓰지 않음).', added: '견본으로 등록했습니다 ({0}). 같은 모양 {1}개도 함께 셌습니다.',
      many: '이 견본으로 다른 기호가 {0}개 늘어납니다 ({1}). 정말 같은 기호인가요?\n[확인] 견본으로 등록 · [취소] 이 도면에만 추가',
      copied: '수량을 복사했습니다 (엑셀에 붙여넣을 수 있습니다).', placed: '결과를 캔버스에 PDF로 놓았습니다.',
      editSleeve: '스리브 고치기', dia: '구경', wall: '벽두께', unknown: '모름', ok: '확인', cancel: '취소', nearCode: '근처 기초: {0}',
      walls: '벽두께별 (mm)', wallNote: '벽두께 = 스리브 방향 벽의 평행한 두 선 사이 (통심 1스팬 = 910 환산). 그림의 숫자 = 벽두께',
      wallRef: '스리브 도면에서 잴 수 없는 벽두께는 앙카 복도({0}쪽)에서 쟀습니다',
      tri: '3회 확인: 기준({0}) {1} / 최소({2}) {3} / 최대({4}) {5} / 확인 {6}', triSame: '3회 모두 일치', triVague: '애매한 곳 {0}곳 (세었음 · 그림의 번호 사각형)',
      triNone: '3회 확인: 없음 (글자로 센 도면은 모양을 비교하지 않습니다)', textCheck: '글자 확인: 글자로 센 {0} / 확인 {1} · 세지 않은 φ 글자 {2}곳 (미확인 {3})',
      jww: 'JWW·DXF 대조…', jwwPdf: 'PDF', cadDiff: '차', cadSame: '{0}: PDF와 일치', cadDiffN: '{0}: PDF와 다른 곳 {1}곳 (검은 큰 동그라미)',
      cadShow: '{0} 그림 보기', pdfShow: 'PDF 그림 보기', cadClear: '대조 해제', cadCant: '{0}을(를) 읽을 수 없습니다: ', cadCantCount: '{0}로 셀 수 없습니다: ',
      cadInfo: '{0}: {1} (선 {2} · 원호 {3} · 글자 {4})', cadFirst: '먼저 PDF를 세어야 대조할 수 있습니다.', allSame: '【모두 일치】',
      allPages: '다른 페이지도 찾기…', countIt: '세기', dropIt: '빼기', range: '범위', file: '파일', samples: '견본 {0}개 (이 PC)', hand: '손으로 고친 곳 {0}', engine: 'aiwa 산출 엔진 {0}'
    },
    ja: {
      anchor: 'アンカー算出', sleeve: 'スリーブ算出', page: 'ページ', recount: 'もう一度 数える', copy: '表を 複写', print: '印刷',
      place: 'キャンバスに 結果を 置く', kind: '種類', count: '数量', total: '合計', extra: 'アンカーではない 記号 (合計に 入れない)',
      loading: 'PDF を 読み込み中…', counting: '{0} ページの 記号を 数えています…', none: 'アンカーボルトの 凡例と 通り芯 (X0・Y0 …) の ある ページが 見つかりません。\n（CAD から出した PDF だけ。スキャン・印刷した PDF は 読めません）',
      noneSleeve: '配管スリーブ凡例 (または スリーブの 文字) と 通り芯の ある ページが 見つかりません。\n（CAD から出した PDF だけ）',
      cant: '数えられません: ', cantOpen: 'PDF を 読めません: ', notAnchor: 'アンカーではない（外す）', notSleeve: 'スリーブではない（外す）', addHere: 'ここに 追加',
      tapHint: '丸を 押すと 外す・種類の 変更、空いた 所を 押すと 追加。ホイール: 拡大/縮小 · ドラッグ: 移動',
      learned: '見本に 登録しました。同じ形の 記号は 次から この種類で 数えます', learnedNeg: '見本に 登録しました（アンカーではない）。同じ形の 記号 {0} 個も 外れました',
      onlyHere: '記号の 線が 取り出せないので この図面だけ 直しました（見本には しません）', likeLegend: '凡例の 記号と 同じ形なので 見本に しません（この図面だけ 直しました）',
      addedOnly: 'そこに 記号の 線が 見つからないので この図面だけ 足しました（見本には しません）', added: '見本に 登録しました（{0}）。同じ形の 記号 {1} 個も 数えました',
      many: 'この 見本で 他の 記号が {0} 個 増えます（{1}）。本当に 同じ 記号ですか？\n[OK] 見本に する · [キャンセル] この図面だけ 足す',
      copied: '数量を 複写しました（Excel に 貼れます）', placed: '結果を キャンバスに PDF で 置きました',
      editSleeve: 'スリーブを 直す', dia: '口径', wall: '壁厚', unknown: '不明', ok: 'OK', cancel: 'キャンセル', nearCode: '近くの 基礎: {0}',
      walls: '壁厚別（mm）', wallNote: '壁厚 = スリーブの 向きの 壁の 平行な 線 2 本の 間（通り芯 1 スパン = 910 と して 換算）。図の 数字 = 壁厚',
      wallRef: 'スリーブ図で 測れない 壁厚は アンカー伏図（{0} ページ）で 測定',
      tri: '3 回 確認: 基準({0}) {1} / 最小({2}) {3} / 最大({4}) {5} / 確認 {6}', triSame: '3 回とも 一致', triVague: 'あいまい {0} か所（数えて います・図の 番号の 四角）',
      triNone: '3 回 確認: なし（文字で 数えた 図面は 形を 比べないので 確認 しません）', textCheck: '文字 確認: 文字で 数えた {0} / 確認 {1} · 数えない φ の 文字 {2} か所（未確認 {3}）',
      jww: 'JWW・DXF と 比べる…', jwwPdf: 'PDF', cadDiff: '差', cadSame: '{0}: PDF と 一致', cadDiffN: '{0}: PDF と 違う {1} か所（黒の 大きい 丸）',
      cadShow: '{0} の 図を 見る', pdfShow: 'PDF の 図を 見る', cadClear: '比べるのを やめる', cadCant: '{0} を 読めません: ', cadCantCount: '{0} で 数えられません: ',
      cadInfo: '{0}: {1}（線 {2}・円弧 {3}・文字 {4}）', cadFirst: '先に PDF を 数えてください', allSame: '【すべて 一致】',
      allPages: '他の ページも 探す…', countIt: '数える', dropIt: '外す', range: '範囲', file: 'ファイル', samples: '見本 {0} 個（この PC）', hand: '手直し {0}', engine: 'aiwa 算出エンジン {0}'
    },
    en: {
      anchor: 'Anchor count', sleeve: 'Sleeve count', page: 'Page', recount: 'Count again', copy: 'Copy table', print: 'Print',
      place: 'Place result on canvas', kind: 'Kind', count: 'Qty', total: 'Total', extra: 'Not anchors (not in the total)',
      loading: 'Reading the PDF…', counting: 'Counting symbols on page {0}…', none: 'No page with an anchor bolt legend and grid lines (X0, Y0 …) was found.\n(CAD PDFs only; scanned or printed PDFs cannot be read)',
      noneSleeve: 'No page with a pipe sleeve legend (or sleeve texts) and grid lines was found.\n(CAD PDFs only)',
      cant: 'Cannot count: ', cantOpen: 'Cannot read the PDF: ', notAnchor: 'Not an anchor (remove)', notSleeve: 'Not a sleeve (remove)', addHere: 'Add here',
      tapHint: 'Click a circle to remove it or change its kind; click an empty spot to add one. Wheel: zoom · drag: move',
      learned: 'Saved as a sample. The same shape is counted this way from now on.', learnedNeg: 'Saved as a sample (not an anchor). {0} more of the same shape were removed.',
      onlyHere: 'The symbol\'s lines could not be taken out, so only this drawing was corrected (no sample).', likeLegend: 'Same shape as a legend symbol, so it is not used as a sample (only this drawing corrected).',
      addedOnly: 'No symbol lines there, so it was added to this drawing only (no sample).', added: 'Saved as a sample ({0}). {1} more of the same shape were counted.',
      many: 'This sample adds {0} more symbols ({1}). Are they really the same symbol?\n[OK] save the sample · [Cancel] add to this drawing only',
      copied: 'Quantities copied (paste into Excel).', placed: 'The result was placed on the canvas as a PDF.',
      editSleeve: 'Correct sleeve', dia: 'Diameter', wall: 'Wall', unknown: 'unknown', ok: 'OK', cancel: 'Cancel', nearCode: 'Nearby footing: {0}',
      walls: 'By wall thickness (mm)', wallNote: 'Wall = distance between the two parallel lines of the wall the sleeve faces (one grid span = 910). Number in the figure = wall',
      wallRef: 'Walls not measurable on the sleeve drawing were measured on the anchor plan (page {0})',
      tri: '3-pass check: base({0}) {1} / min({2}) {3} / max({4}) {5} / checked {6}', triSame: 'all 3 agree', triVague: '{0} uncertain (counted; numbered squares)',
      triNone: '3-pass check: none (drawings counted from texts are not compared by shape)', textCheck: 'Text check: counted {0} / checked {1} · φ texts not counted {2} (open {3})',
      jww: 'Compare JWW / DXF…', jwwPdf: 'PDF', cadDiff: 'Diff', cadSame: '{0}: same as the PDF', cadDiffN: '{0}: {1} differences from the PDF (big black circles)',
      cadShow: 'Show the {0} drawing', pdfShow: 'Show the PDF drawing', cadClear: 'Stop comparing', cadCant: 'Cannot read the {0}: ', cadCantCount: 'Cannot count with the {0}: ',
      cadInfo: '{0}: {1} (lines {2} · arcs {3} · texts {4})', cadFirst: 'Count the PDF first.', allSame: '[All agree]',
      allPages: 'Look in other pages…', countIt: 'Count', dropIt: 'Remove', range: 'Range', file: 'File', samples: '{0} samples (this PC)', hand: '{0} hand corrections', engine: 'aiwa engine {0}'
    }
  };
  var lang = 'ko', S = T.ko;
  function t(k) { var a = arguments, s = S[k] != null ? S[k] : (T.en[k] || k); return s.replace(/\{(\d)\}/g, function (_, i) { return a[+i + 1]; }); }

  // ------------------------------------------------------------------ state
  var st = { mode: 'anchor', file: '', bytes: null, pages: [], page: null, x0: '', x1: '', y0: '', y1: '', result: null, key: '',
             adds: [], dels: [], ok: {}, samples: [], busy: null, engine: '', only: 0,
             cad: null /* {file, info, res, err, show} */ };
  var $ = function (id) { return document.getElementById(id); };
  var sleeve = function () { return st.mode === 'sleeve'; };
  function mine() { return st.samples.filter(function (s) { return (s.mode === 'sleeve') === sleeve(); }); }
  function newId() { return Date.now().toString(36) + Math.random().toString(36).slice(2, 8); }
  function msg(e) { return String(e && e.message || e).replace(/^(Error|Exception): ?/, ''); }

  // ------------------------------------------------------------------ from FastDesk
  window.fdInit = function (o) {
    lang = T[o.lang] ? o.lang : 'en';
    S = T[lang];
    if (o.theme) document.documentElement.setAttribute('data-theme', o.theme);
    st.mode = o.mode === 'sleeve' ? 'sleeve' : 'anchor';
    st.file = o.file || '';
    st.samples = Array.isArray(o.samples) ? o.samples : [];
    st.engine = o.engine || '';
    st.only = st.prefer = +o.only || 0;
    labels();
    open(o.pdf);
  };

  function labels() {
    $('mAnchor').textContent = t('anchor');
    $('mSleeve').textContent = t('sleeve');
    $('lPage').textContent = t('page');
    $('recount').textContent = t('recount');
    $('copy').textContent = t('copy');
    $('print').textContent = t('print');
    $('place').textContent = t('place');
    $('jww').textContent = t('jww');
    document.querySelectorAll('#modes button').forEach(function (b) { b.classList.toggle('on', b.dataset.mode === st.mode); });
  }

  // ------------------------------------------------------------------ busy / status
  var tick = null;
  function busy(text) {
    st.busy = text;
    $('status').textContent = text || '';
    clearInterval(tick);
    if (text) tick = setInterval(function () { $('status').textContent = window.aiwaAnchorStatus || st.busy || ''; }, 300);
    ['recount', 'copy', 'print', 'place', 'jww', 'page', 'x0', 'x1', 'y0', 'y1'].forEach(function (id) { $(id).disabled = !!text || (id !== 'page' && id !== 'recount' && !st.result); });
  }
  function toast(text, error) {
    var el = $('toast');
    el.textContent = text;
    el.className = error ? 'error' : '';
    el.hidden = false;
    clearTimeout(el._t);
    el._t = setTimeout(function () { el.hidden = true; }, 4200);
  }
  function empty(text) { $('empty').textContent = text || ''; $('empty').style.display = text ? 'flex' : 'none'; }

  // ------------------------------------------------------------------ open / count
  function open(url) {
    st.url = url;
    busy(t('loading'));
    empty('');
    fetch(url).then(function (r) { return r.arrayBuffer(); }).then(function (buf) {
      st.bytes = new Uint8Array(buf);
      return window.aiwaAnchorOpen(st.bytes, st.only || 0);
    }).then(function (json) {
      var j = JSON.parse(json);
      st.pages = j.pages || [];
      st.partial = !!j.askedOk; // only the asked page was read
      busy(null);
      choosePage();
    }).catch(function (e) { busy(null); empty(t('cantOpen') + msg(e)); });
  }

  function okPage(p) { return (sleeve() ? p.sleeve : p.legend) && p.ax.length >= 2 && p.ay.length >= 2; }

  function choosePage() {
    var ok = st.pages.filter(okPage);
    if (!ok.length && st.partial) {
      // the viewer's page has no legend for this mode: read all pages
      st.only = 0;
      open(st.url);
      return;
    }
    fillPages(ok);
    if (!ok.length) { st.result = null; render(); empty(sleeve() ? t('noneSleeve') : t('none')); return; }
    // the page asked for (viewer: this page) first, then a page whose title says what it is
    var want = ok.filter(function (p) { return p.page === st.prefer; })[0] ||
      ok.filter(function (p) { return sleeve() ? /付帯|スリーブ/.test(p.title) : /アンカー/.test(p.title); })[0] || ok[0];
    select(want);
    count();
  }

  function fillPages(ok) {
    var sel = $('page');
    sel.innerHTML = '';
    ok.forEach(function (p) {
      var o = document.createElement('option');
      o.value = p.page;
      o.textContent = p.page + (p.title ? '  ' + short(p.title) : '');
      sel.appendChild(o);
    });
    if (st.partial) {
      var a = document.createElement('option');
      a.value = 'all';
      a.textContent = t('allPages');
      sel.appendChild(a);
    }
  }

  function select(p) {
    st.page = p;
    $('page').value = p.page;
    function fill(id, list, v) {
      var s = $(id);
      s.innerHTML = '';
      list.forEach(function (n) { var o = document.createElement('option'); o.value = o.textContent = n; s.appendChild(o); });
      s.value = v;
    }
    st.x0 = p.ax[0]; st.x1 = p.ax[p.ax.length - 1];
    st.y0 = p.ay[0]; st.y1 = p.ay[p.ay.length - 1];
    fill('x0', p.ax, st.x0); fill('x1', p.ax, st.x1);
    fill('y0', p.ay, st.y0); fill('y1', p.ay, st.y1);
  }

  function key() { return [st.mode, st.page && st.page.page, st.x0, st.x1, st.y0, st.y1].join('|'); }

  function count() {
    var p = st.page;
    if (!p || st.busy) return;
    busy(t('counting', p.page));
    window.aiwaAnchorCount(p.page, st.x0, st.x1, st.y0, st.y1, JSON.stringify(mine()), st.mode).then(function (json) {
      var r = JSON.parse(json);
      st.result = r;
      st.key = key();
      st.adds = []; st.dels = []; st.ok = {};
      busy(null);
      empty('');
      countCad();
      fitView();
      render();
    }).catch(function (e) { busy(null); st.result = null; render(); empty(t('cant') + msg(e)); });
  }

  // ------------------------------------------------------------------ marks
  function near(a, x, y, d) { return Math.abs(a.x - x) < d && Math.abs(a.y - y) < d; }
  function marks() {
    var r = st.result;
    if (!r) return [];
    var out = [];
    (r.marks || []).forEach(function (m) {
      if (m[0] === BOX) return;
      if (st.dels.some(function (d) { return Math.abs(d[0] - m[1]) < 1.5 && Math.abs(d[1] - m[2]) < 1.5; })) return;
      out.push({ kind: String(m[0]), x: +m[1], y: +m[2], sample: m[3] === 1, wall: m.length > 4 ? (+m[4] || 0) : 0, code: m.length > 5 ? String(m[5] || '') : '' });
    });
    return out.concat(st.adds);
  }
  function isSleeve(k) { return sleeve() && k !== BOX && k !== 'VU管' && k.indexOf('区画') !== 0; }
  function all() {
    var n = {};
    marks().forEach(function (m) { n[m.kind] = (n[m.kind] || 0) + 1; });
    return (st.result && st.result.legend || []).filter(function (e) { return e.kind !== BOX; }).map(function (e) {
      return Object.assign({}, e, { count: n[e.kind] || 0 });
    });
  }
  function legend() { return all().filter(function (e) { return !e.extra; }); }
  function extras() { return all().filter(function (e) { return e.extra; }); }
  function total() { return marks().filter(function (m) { return sleeve() ? isSleeve(m.kind) : m.kind !== BOX; }).length; }
  function colorOf(kind) { var e = all().filter(function (x) { return x.kind === kind; })[0]; return e && e.color || '#000'; }
  function labelOf(kind) { var e = all().filter(function (x) { return x.kind === kind; })[0]; return e && e.label || kind; }
  function checks() {
    return (st.result && st.result.checks || []).map(function (c) { return { x: +c[0], y: +c[1], base: String(c[2]), other: String(c[3]), why: String(c[4]), t: c.length > 5 ? String(c[5]) : '' }; });
  }
  function textMode() { return !!(st.result && st.result.textCheck); }
  function ckey(c) { return c.x + ',' + c.y; }

  function byWall() {
    var tb = {};
    marks().forEach(function (m) {
      if (!isSleeve(m.kind) && m.kind.indexOf('区画') !== 0) return;
      var r = tb[m.wall] = tb[m.wall] || {};
      r[m.kind] = (r[m.kind] || 0) + 1;
    });
    return Object.keys(tb).map(Number).sort(function (a, b) { return b - a; }).map(function (w) { return [w, tb[w]]; });
  }
  function codesByWall() {
    var tb = {};
    marks().forEach(function (m) {
      if (!isSleeve(m.kind) || !m.code) return;
      var r = tb[m.wall] = tb[m.wall] || {};
      r[m.code] = (r[m.code] || 0) + 1;
    });
    var out = {};
    Object.keys(tb).forEach(function (w) { out[w] = Object.keys(tb[w]).sort(function (a, b) { return tb[w][b] - tb[w][a]; }); });
    return out;
  }
  function sleeveKinds() { return legend().map(function (e) { return e.kind; }).filter(isSleeve); }
  function blockKinds() { return legend().map(function (e) { return e.kind; }).filter(function (k) { return k.indexOf('区画') === 0; }); }

  // ------------------------------------------------------------------ JWW / DXF comparison (as in aiwa)
  function cadName() { return st.cad && /\.dxf$/i.test(st.cad.file) ? 'DXF' : 'JWW'; }
  function cadMarks() {
    var r = st.cad && st.cad.res;
    if (!r) return [];
    return (r.marks || []).filter(function (m) { return m[0] !== BOX; }).map(function (m) {
      return { kind: String(m[0]), x: +m[1], y: +m[2], wall: m.length > 4 ? (+m[4] || 0) : 0, code: m.length > 5 ? String(m[5] || '') : '' };
    });
  }
  // PDF marks (with corrections) vs CAD marks by position: same kind within 2pt = same
  function cmp() {
    var a = marks(), b = cadMarks(), used = b.map(function () { return false; });
    function nr(m, o) { return Math.abs(m.x - o.x) < 2 && Math.abs(m.y - o.y) < 2; }
    var same = 0, kind = [], onlyA = [];
    a.forEach(function (m) {
      var j = -1, i;
      for (i = 0; i < b.length; i++) if (!used[i] && b[i].kind === m.kind && nr(m, b[i])) { j = i; break; }
      if (j >= 0) { used[j] = true; same++; return; }
      for (i = 0; i < b.length; i++) if (!used[i] && nr(m, b[i])) { j = i; break; }
      if (j >= 0) { used[j] = true; kind.push([m, b[j]]); return; }
      onlyA.push(m);
    });
    return { same: same, kind: kind, pdf: onlyA, cad: b.filter(function (_, i) { return !used[i]; }) };
  }
  function cadSame() {
    if (!st.cad || !st.cad.res) return null;
    var c = cmp();
    return !c.kind.length && !c.pdf.length && !c.cad.length;
  }
  function cadDiffMarks() {
    if (!st.cad || !st.cad.res) return [];
    var c = cmp();
    return c.pdf.concat(c.cad, c.kind.map(function (k) { return k[0]; }));
  }
  function cadCount() { var n = {}; cadMarks().forEach(function (m) { n[m.kind] = (n[m.kind] || 0) + 1; }); return n; }
  function cadTotal() { return cadMarks().filter(function (m) { return sleeve() ? isSleeve(m.kind) : m.kind !== BOX; }).length; }
  function cadLine() {
    var s = cadSame();
    if (s == null) return '';
    var c = cmp();
    return s ? t('cadSame', cadName()) : t('cadDiffN', cadName(), c.kind.length + c.pdf.length + c.cad.length);
  }
  function countCad() {
    if (!st.cad || !st.cad.info || !st.result) return;
    try {
      st.cad.res = JSON.parse(window.aiwaAnchorCountJww(JSON.stringify(mine())));
      st.cad.err = null;
    } catch (e) { st.cad.res = null; st.cad.err = t('cadCantCount', cadName()) + msg(e); }
  }
  function pickCad(file) {
    var fr = new FileReader();
    fr.onload = function () {
      st.cad = { file: file.name, info: null, res: null, err: null, show: false };
      try {
        st.cad.info = JSON.parse(window.aiwaAnchorJwwOpen(new Uint8Array(fr.result)));
        if (st.result && st.key === key()) countCad();
        else st.cad.err = t('cadFirst');
      } catch (e) { st.cad.err = t('cadCant', cadName()) + msg(e); st.cad.info = null; }
      render();
    };
    fr.readAsArrayBuffer(file);
  }
  function clearCad() {
    try { window.aiwaAnchorJwwClear(); } catch (e) { }
    st.cad = null;
    render();
  }
  var showCad = function () { return !!(st.cad && st.cad.show && st.cad.res && st.cad.res.image); };

  // ------------------------------------------------------------------ side panel
  function short(s) { s = String(s); return s.length > 60 ? s.slice(0, 60) + '…' : s; }
  function esc(s) { return String(s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); }

  function triLine() {
    var base = triLine0(), c = cadLine();
    var all = st.result && st.result.checks && !checks().length && cadSame() === true;
    return (all ? t('allSame') + ' ' : '') + base + (c ? (base ? '\n' : '') + c : '');
  }
  function triLine0() {
    var r = st.result;
    if (!r) return '';
    if (!r.checks) return sleeve() ? t('triNone') : '';
    var cs = checks();
    if (textMode()) {
      var open = cs.filter(function (c) { return !st.ok[ckey(c)]; }).length;
      return t('textCheck', r.total || 0, total(), cs.length, open);
    }
    var th = (r.th || (sleeve() ? [0.8, 0.85, 0.75] : [0.85, 0.9, 0.8])).map(function (v) { return (+v).toFixed(2); });
    var tt = r.triTotal || {};
    return t('tri', th[0], tt.base != null ? tt.base : r.total, th[2], tt.min != null ? tt.min : '-', th[1], tt.max != null ? tt.max : '-', total()) +
      ' · ' + (cs.length ? t('triVague', cs.length) : t('triSame'));
  }

  function tablesHtml() {
    var cad = st.cad && st.cad.res, jn = cad ? cadCount() : {};
    function cols(k, n) { return cad ? '<td class="n">' + (jn[k] || 0) + '</td><td class="n">' + diff((jn[k] || 0) - n) + '</td>' : ''; }
    function diff(d) { return d === 0 ? '' : '<b style="color:var(--accent)">' + (d > 0 ? '+' : '') + d + '</b>'; }
    var h = '<table><tr><th>' + esc(t('kind')) + '</th><th class="n">' + esc(cad ? t('jwwPdf') : t('count')) + '</th>' +
      (cad ? '<th class="n">' + cadName() + '</th><th class="n">' + esc(t('cadDiff')) + '</th>' : '') + '</tr>';
    legend().forEach(function (e) {
      h += '<tr><td><span class="dot" style="background:' + esc(e.color || '#000') + '"></span>' + esc(e.label) + '</td><td class="n">' + e.count + '</td>' + cols(e.kind, e.count) + '</tr>';
    });
    h += '<tr class="total"><td>' + esc(t('total')) + '</td><td class="n">' + total() + '</td>' +
      (cad ? '<td class="n">' + cadTotal() + '</td><td class="n">' + diff(cadTotal() - total()) + '</td>' : '') + '</tr></table>';
    var ex = extras();
    if (ex.length) {
      h += '<div class="note">' + esc(t('extra')) + '</div><table>';
      ex.forEach(function (e) { h += '<tr><td>' + esc(e.label) + '</td><td class="n">' + e.count + '</td></tr>'; });
      h += '</table>';
    }
    if (sleeve()) {
      var bw = byWall();
      if (bw.length) {
        var ks = sleeveKinds(), bs = blockKinds(), cs = codesByWall();
        h += '<h3>' + esc(t('walls')) + '</h3><table><tr><th>' + esc(t('wall')) + '</th>';
        ks.forEach(function (k) { h += '<th class="n" style="color:' + esc(colorOf(k)) + '">' + esc(k) + '</th>'; });
        h += '<th class="n">' + esc(t('total')) + '</th>';
        bs.forEach(function (k) { h += '<th class="n">' + esc(k.replace('区画貫通', '区画')) + '</th>'; });
        h += '</tr>';
        bw.forEach(function (row) {
          var w = row[0], v = row[1], sum = 0;
          h += '<tr><td>' + (w > 0 ? w : '?') + '</td>';
          ks.forEach(function (k) { sum += v[k] || 0; h += '<td class="n">' + (v[k] || '') + '</td>'; });
          h += '<td class="n"><b>' + sum + '</b></td>';
          bs.forEach(function (k) { h += '<td class="n">' + (v[k] || '') + '</td>'; });
          h += '</tr>';
        });
        h += '</table>';
        Object.keys(cs).forEach(function (w) { h += '<div class="note">' + (+w > 0 ? w : '?') + ': ' + esc(cs[w].slice(0, 3).join('・')) + '</div>'; });
        if (st.result.wallPage != null) h += '<div class="note" style="color:var(--ok)">' + esc(t('wallRef', st.result.wallPage)) + '</div>';
        h += '<div class="note">' + esc(t('wallNote')) + '</div>';
      }
    }
    return h;
  }

  function renderSide() {
    var side = $('side');
    if (!st.result) { side.innerHTML = '<div class="note">' + esc(st.file) + '</div>'; return; }
    var h = '<div class="note"><b>' + esc(st.file) + '</b><br>' + esc(t('page')) + ' ' + st.page.page + ' · ' + esc(t('range')) + ' ' +
      esc(st.x0 + '~' + st.x1 + ' · ' + st.y0 + '~' + st.y1) + '</div>';
    h += tablesHtml();
    var tl = triLine();
    if (tl) h += '<div class="note" style="white-space:pre-line">' + esc(tl) + '</div>';
    if (st.cad) {
      var inf = st.cad.info;
      if (inf) h += '<div class="note">' + esc(t('cadInfo', cadName(), st.cad.file, inf.lines, inf.arcs, inf.texts)) + '</div>';
      if (st.cad.err) h += '<div class="note warn">' + esc(st.cad.err) + '</div>';
      h += '<div class="note">' + (st.cad.res && st.cad.res.image ? '<button id="cadView">' + esc(showCad() ? t('pdfShow') : t('cadShow', cadName())) + '</button> ' : '') +
        '<button id="cadClear">' + esc(t('cadClear')) + '</button></div>';
    }
    if (textMode()) {
      checks().forEach(function (c, i) {
        if (st.ok[ckey(c)]) return;
        h += '<div class="note warn">#' + (i + 1) + ' 「' + esc(c.t) + '」 <button data-ck="' + i + '" data-v="1">' + esc(t('countIt')) + '</button> <button data-ck="' + i + '" data-v="0">' + esc(t('dropIt')) + '</button></div>';
      });
    }
    h += '<div class="note">' + esc(t('tapHint')) + '</div>';
    var hand = st.adds.length + st.dels.length;
    h += '<div class="note">' + esc(t('samples', mine().length)) + (hand ? ' · ' + esc(t('hand', hand)) : '') + (st.engine ? '<br>' + esc(t('engine', st.engine)) : '') + '</div>';
    side.innerHTML = h;
    if ($('cadView')) $('cadView').onclick = function () { st.cad.show = !st.cad.show; render(); };
    if ($('cadClear')) $('cadClear').onclick = clearCad;
    side.querySelectorAll('button[data-ck]').forEach(function (b) {
      b.onclick = function () { decide(+b.dataset.ck, b.dataset.v === '1'); };
    });
  }

  // ------------------------------------------------------------------ figure
  function overlaySvg(z, w, h, cadView) {
    var r = st.result, ox = r.ox, oy = r.oy, s = sleeve();
    var out = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ' + w + ' ' + h + '" width="' + w + '" height="' + h + '">';
    (cadView ? cadMarks() : marks()).forEach(function (m) {
      var x = (m.x - ox) * z, y = (m.y - oy) * z, rad = (s ? 9 : 2.8) * z, sw = s ? Math.max(3.5, z * 1.6) : Math.max(1.5, z * 0.6);
      var c = colorOf(m.kind);
      out += '<circle cx="' + x.toFixed(1) + '" cy="' + y.toFixed(1) + '" r="' + rad.toFixed(1) + '" fill="none" stroke="' + c + '" stroke-width="' + sw.toFixed(1) + '"' + (m.hand ? ' stroke-dasharray="' + (sw * 2).toFixed(1) + ' ' + sw.toFixed(1) + '"' : '') + '/>';
      if (isSleeve(m.kind) || m.kind.indexOf('区画') === 0) {
        out += '<text x="' + (x + rad + 2).toFixed(1) + '" y="' + (y - rad).toFixed(1) + '" font-size="' + Math.max(11, z * 5).toFixed(0) + '" font-weight="700" fill="' + c + '">' + (m.wall > 0 ? m.wall : '?') + '</text>';
      }
    });
    // where the PDF and the JWW / DXF differ: big black circles
    cadDiffMarks().forEach(function (m) {
      var x = (m.x - ox) * z, y = (m.y - oy) * z;
      out += '<circle cx="' + x.toFixed(1) + '" cy="' + y.toFixed(1) + '" r="' + ((s ? 13 : 8) * z).toFixed(1) + '" fill="none" stroke="#000" stroke-width="' + Math.max(2.5, z * 1.2).toFixed(1) + '"/>';
    });
    if (cadView) return out + '</svg>';
    checks().forEach(function (c, i) {
      if (textMode() && st.ok[ckey(c)]) return;
      var x = (c.x - ox) * z, y = (c.y - oy) * z, half = Math.max(7, (s ? 13 : 5.5) * z), sw = Math.max(2, 0.8 * z);
      var col = c.why === 'max' ? '#000' : '#00aaff';
      out += '<rect x="' + (x - half).toFixed(1) + '" y="' + (y - half).toFixed(1) + '" width="' + (2 * half).toFixed(1) + '" height="' + (2 * half).toFixed(1) + '" fill="none" stroke="' + col + '" stroke-width="' + sw.toFixed(1) + '"/>';
      out += '<text x="' + (x + half + 1).toFixed(1) + '" y="' + (y - half).toFixed(1) + '" font-size="' + Math.max(11, 4 * z).toFixed(0) + '" fill="' + col + '">' + (i + 1) + '</text>';
    });
    return out + '</svg>';
  }

  function renderFigure() {
    var r = st.result;
    var img = $('img');
    if (!r) { img.removeAttribute('src'); $('ov').outerHTML = '<svg id="ov"></svg>'; return; }
    var cad = showCad(), src = cad ? st.cad.res.image : r.image;
    if (img.getAttribute('src') !== src) img.src = src;
    img.width = r.iw; img.height = r.ih;
    $('ov').outerHTML = overlaySvg(r.zi, r.iw, r.ih, cad).replace('<svg ', '<svg id="ov" ');
  }

  function renderReport() {
    var r = st.result, rep = $('report');
    if (!r) { rep.innerHTML = ''; return; }
    var tl = triLine();
    rep.innerHTML = '<h1>' + esc(t(st.mode)) + ' — ' + esc(st.file) + '</h1>' +
      '<div class="meta">' + esc(t('page')) + ' ' + st.page.page + (st.page.title ? ' ' + esc(short(st.page.title)) : '') + ' · ' + esc(t('range')) + ' ' +
      esc(st.x0 + '~' + st.x1 + ' · ' + st.y0 + '~' + st.y1) + ' · ' + new Date().toLocaleString() + '</div>' +
      (tl ? '<div class="meta">' + esc(tl) + '</div>' : '') +
      '<div class="cols"><div class="tables">' + tablesHtml() + '</div>' +
      '<div class="fig"><img src="' + (r.print || r.image) + '">' + overlaySvg(r.print ? r.zp : r.zi, r.print ? r.pw : r.iw, r.print ? r.ph : r.ih) + '</div></div>';
  }

  function render() {
    renderSide();
    renderFigure();
    renderReport();
    labels();
    busy(st.busy);
  }

  // ------------------------------------------------------------------ pan / zoom
  var view = { s: 1, x: 0, y: 0 };
  function applyView() { $('stage').style.transform = 'translate(' + view.x + 'px,' + view.y + 'px) scale(' + view.s + ')'; }
  function fitView() {
    var r = st.result, v = $('view');
    if (!r) return;
    var s = Math.min(v.clientWidth / r.iw, v.clientHeight / r.ih) * 0.97;
    view.s = s;
    view.x = (v.clientWidth - r.iw * s) / 2;
    view.y = (v.clientHeight - r.ih * s) / 2;
    applyView();
  }
  var drag = null;
  $('view').addEventListener('wheel', function (e) {
    if (!st.result) return;
    e.preventDefault();
    var rect = $('view').getBoundingClientRect(), mx = e.clientX - rect.left, my = e.clientY - rect.top;
    var k = Math.pow(1.0015, -e.deltaY), ns = Math.min(20, Math.max(0.05, view.s * k));
    view.x = mx - (mx - view.x) * ns / view.s;
    view.y = my - (my - view.y) * ns / view.s;
    view.s = ns;
    applyView();
  }, { passive: false });
  $('view').addEventListener('mousedown', function (e) {
    if (e.button !== 0 && e.button !== 1) return;
    drag = { x: e.clientX, y: e.clientY, vx: view.x, vy: view.y, moved: false };
  });
  window.addEventListener('mousemove', function (e) {
    if (!drag) return;
    var dx = e.clientX - drag.x, dy = e.clientY - drag.y;
    if (Math.abs(dx) + Math.abs(dy) > 4) drag.moved = true;
    if (drag.moved) { view.x = drag.vx + dx; view.y = drag.vy + dy; applyView(); }
  });
  window.addEventListener('mouseup', function (e) {
    var d = drag;
    drag = null;
    if (!d || d.moved || e.button !== 0 || !st.result) return;
    var rect = $('view').getBoundingClientRect();
    var px = (e.clientX - rect.left - view.x) / view.s, py = (e.clientY - rect.top - view.y) / view.s;
    var r = st.result;
    tap(r.ox + px / r.zi, r.oy + py / r.zi, e.clientX, e.clientY);
  });
  window.addEventListener('resize', fitView);

  // ------------------------------------------------------------------ menu / modal
  function menu(items, cx, cy) {
    var m = $('menu');
    m.innerHTML = '';
    items.forEach(function (it) {
      var d = document.createElement('div');
      d.textContent = it.text;
      if (it.head) d.className = 'head';
      if (it.color) d.style.color = it.color;
      if (it.run) d.onclick = function () { m.hidden = true; it.run(); };
      m.appendChild(d);
    });
    m.hidden = false;
    var w = m.offsetWidth, h = m.offsetHeight;
    m.style.left = Math.min(cx, window.innerWidth - w - 8) + 'px';
    m.style.top = Math.min(cy, window.innerHeight - h - 8) + 'px';
  }
  window.addEventListener('mousedown', function (e) { if (!$('menu').hidden && !$('menu').contains(e.target)) $('menu').hidden = true; }, true);

  // ------------------------------------------------------------------ corrections (as in aiwa)
  function tap(x, y, cx, cy) {
    if (st.busy || st.key !== key()) return;
    var hit = null, bd = 5;
    marks().forEach(function (m) { var d = Math.hypot(m.x - x, m.y - y); if (d <= bd) { bd = d; hit = m; } });
    var kinds = legend().map(function (e) { return e.kind; });
    if (hit && isSleeve(hit.kind)) return editSleeve(hit, kinds.filter(isSleeve));
    if (hit) {
      var m = hit, items = [{ text: labelOf(m.kind), head: true }, { text: sleeve() ? t('notSleeve') : t('notAnchor'), color: '#c00000', run: function () { fix(m, null); } }];
      kinds.forEach(function (k) { if (k !== m.kind) items.push({ text: '→ ' + labelOf(k), color: colorOf(k), run: function () { fix(m, k); } }); });
      menu(items, cx, cy);
    } else {
      var adds = [{ text: t('addHere'), head: true }];
      kinds.forEach(function (k) { adds.push({ text: labelOf(k), color: colorOf(k), run: function () { add(x, y, k); } }); });
      menu(adds, cx, cy);
    }
  }

  function shapeAt(x, y) { try { var j = JSON.parse(window.aiwaAnchorPick(x, y)); return j && typeof j === 'object' && !Array.isArray(j) ? j : null; } catch (e) { return null; } }
  function legendSeg(kind) { try { var j = JSON.parse(window.aiwaAnchorLegend(kind)); return Array.isArray(j) ? j : null; } catch (e) { return null; } }
  function likeLegend(p) { var l = p.legend || {}; return Object.keys(l).some(function (k) { return typeof l[k] === 'number' && l[k] >= 0.95; }); }
  function sample(p, kind, leg) {
    var s = { id: newId(), kind: kind || 'アンカーではない', seg: p.seg, size: p.size, file: st.file, page: st.page ? st.page.page : 0, by: 'FastDesk', at: new Date().toISOString() };
    if (!kind) s.neg = true;
    if (leg) s.leg = leg;
    if (kind && p.lsize && p.lsize[kind] != null) s.lsize = p.lsize[kind];
    if (sleeve()) s.mode = 'sleeve';
    return s;
  }
  function saveSamples() { post({ type: 'samples', samples: st.samples }); }
  function recount() {
    var j = JSON.parse(window.aiwaAnchorRecount(JSON.stringify(mine())));
    st.result = Object.assign({}, st.result, j);
    countCad();
  }
  // save a sample and count again at once; returns the change in the total (before − after)
  function learn(x) {
    var before = total();
    try {
      st.samples.push(x);
      saveSamples();
      recount();
      return before - total();
    } catch (e) { toast(msg(e), true); return null; }
  }
  function local(m, kind, wall) {
    st.adds = st.adds.filter(function (a) { return !near(a, m.x, m.y, 1.5); });
    st.dels.push([m.x, m.y]);
    if (kind) st.adds.push({ kind: kind, x: m.x, y: m.y, hand: true, wall: wall != null ? wall : m.wall, code: m.code });
  }
  function nowAt(m) { return marks().filter(function (o) { return near(o, m.x, m.y, 1.5); })[0]; }

  function fix(m, kind) {
    var p = m.hand || kind === BOX || m.kind === BOX ? null : shapeAt(m.x, m.y);
    if (!p) { local(m, kind); if (!m.hand) toast(t('onlyHere')); render(); return; }
    if (likeLegend(p)) { local(m, kind); toast(t('likeLegend')); render(); return; }
    var leg = kind ? legendSeg(kind) : null;
    if (kind && !leg) { local(m, kind); render(); return; }
    var n = learn(sample(p, kind, leg));
    if (n == null) return;
    var now = nowAt(m);
    if (kind ? (!now || now.kind !== kind) : !!now) local(m, kind);
    toast(kind ? t('learned') : t('learnedNeg', Math.max(0, n - 1)));
    render();
  }

  function handMark(kind, x, y) {
    var wall = 0, code = '';
    if (sleeve()) { try { var w = JSON.parse(window.aiwaAnchorWallAt(x, y)); wall = +w[0] || 0; code = String(w[1] || ''); } catch (e) { } }
    return { kind: kind, x: x, y: y, hand: true, wall: wall, code: code };
  }

  function add(x, y, kind) {
    var p = shapeAt(x, y), leg = legendSeg(kind);
    var px = p ? +p.x : x, py = p ? +p.y : y;
    function localAdd() { st.adds.push(handMark(kind, px, py)); }
    function there() { return marks().some(function (o) { return o.kind === kind && near(o, px, py, 1.5); }); }
    if (!p || !leg) { localAdd(); toast(t('addedOnly')); render(); return; }
    var before = total(), x0 = sample(p, kind, leg);
    var n = learn(x0);
    if (n == null) return;
    var more = -n - 1;
    if (more > 3 && !window.confirm(t('many', more, kind))) {
      st.samples = st.samples.filter(function (s) { return s.id !== x0.id; });
      saveSamples();
      try { recount(); } catch (e) { toast(msg(e), true); return; }
      if (!there()) localAdd();
      toast(t('addedOnly'));
      render();
      return;
    }
    if (!there()) localAdd();
    toast(t('added', kind, Math.max(0, more)));
    render();
  }

  function editSleeve(m, kinds) {
    var box = $('modalBox');
    var opts = kinds.map(function (k) { return '<option value="' + esc(k) + '"' + (k === m.kind ? ' selected' : '') + '>' + esc(labelOf(k)) + '</option>'; }).join('');
    box.innerHTML = '<h3 style="margin:0 0 8px">' + esc(t('editSleeve')) + '</h3>' +
      (m.code ? '<div class="note">' + esc(t('nearCode', m.code)) + '</div>' : '') +
      '<div class="row"><span>' + esc(t('dia')) + '</span><select id="eKind">' + opts + '</select></div>' +
      '<div class="row"><span>' + esc(t('wall')) + '</span><input id="eWall" type="number" min="0" style="width:90px" placeholder="' + esc(t('unknown')) + '" value="' + (m.wall > 0 ? m.wall : '') + '"> mm</div>' +
      '<div class="actions"><button id="eDrop" style="color:#c00000">' + esc(t('notSleeve')) + '</button><span style="flex:1"></span>' +
      '<button id="eCancel">' + esc(t('cancel')) + '</button><button id="eOk" class="primary">' + esc(t('ok')) + '</button></div>';
    $('modal').hidden = false;
    $('eWall').focus();
    function close() { $('modal').hidden = true; }
    $('eCancel').onclick = close;
    $('eDrop').onclick = function () { close(); fix(m, null); };
    function ok() {
      var kind = $('eKind').value || m.kind, w = parseInt($('eWall').value, 10) || 0;
      close();
      if (kind !== m.kind) {
        fix(m, kind);
        var now = nowAt(m);
        if (now && now.wall !== w) { local(now, now.kind, w); render(); }
      } else if (w !== m.wall) { local(m, m.kind, w); render(); }
    }
    $('eOk').onclick = ok;
    $('eWall').onkeydown = function (e) { if (e.key === 'Enter') ok(); if (e.key === 'Escape') close(); };
  }

  // text-mode sleeve checks: count it (kind from the text) or drop it
  function decide(i, countIt) {
    var c = checks()[i];
    var now = c.base ? marks().filter(function (o) { return near(o, c.x, c.y, 1.5); })[0] : null;
    var kind = c.base || c.other;
    if (countIt) {
      if (!now) st.adds.push(handMark(kind, c.x, c.y));
      else if (now.kind !== kind) local(now, kind);
    } else if (now) local(now, null);
    st.ok[ckey(c)] = true;
    render();
  }

  // ------------------------------------------------------------------ table copy / print / place
  function tsv() {
    var cad = st.cad && st.cad.res, jn = cad ? cadCount() : {};
    function cols(k, n) { return cad ? '\t' + (jn[k] || 0) + '\t' + ((jn[k] || 0) - n) : ''; }
    var b = [st.file + '\t' + st.page.page + '\t' + st.x0 + '~' + st.x1 + '・' + st.y0 + '~' + st.y1 + (cad ? '\t' + cadName() + ': ' + st.cad.file : ''),
      t('kind') + '\t' + (cad ? 'PDF\t' + cadName() + '\t' + t('cadDiff') : t('count'))];
    legend().forEach(function (e) { b.push(e.label + '\t' + e.count + cols(e.kind, e.count)); });
    b.push(t('total') + '\t' + total() + (cad ? '\t' + cadTotal() + '\t' + (cadTotal() - total()) : ''));
    extras().forEach(function (e) { b.push(e.label + '\t' + e.count); });
    if (sleeve()) {
      var ks = sleeveKinds(), bs = blockKinds(), cs = codesByWall();
      b.push('');
      b.push(t('walls') + '\t' + ks.join('\t') + '\t' + t('total') + '\t' + bs.join('\t'));
      byWall().forEach(function (row) {
        var n = ks.map(function (k) { return row[1][k] || 0; });
        b.push((row[0] > 0 ? row[0] : '?') + '\t' + n.join('\t') + '\t' + n.reduce(function (a, c) { return a + c; }, 0) + '\t' +
          bs.map(function (k) { return row[1][k] || 0; }).join('\t') + '\t' + (cs[row[0]] || []).join('・'));
      });
    }
    return b.join('\r\n');
  }

  // ------------------------------------------------------------------ controls
  document.querySelectorAll('#modes button').forEach(function (b) {
    b.onclick = function () {
      if (st.busy || b.dataset.mode === st.mode) return;
      st.mode = b.dataset.mode;
      if (st.cad) st.cad.res = null;
      labels();
      post({ type: 'mode', mode: st.mode });
      if (st.pages.length) choosePage();
    };
  });
  $('page').onchange = function () {
    if ($('page').value === 'all') { st.only = 0; open(st.url); return; }
    var p = st.pages.filter(function (x) { return String(x.page) === $('page').value; })[0];
    if (p) { select(p); count(); }
  };
  ['x0', 'x1', 'y0', 'y1'].forEach(function (id) { $(id).onchange = function () { st[id] = $(id).value; count(); }; });
  $('recount').onclick = count;
  $('jww').onclick = function () { if (!st.busy) $('jwwFile').click(); };
  $('jwwFile').onchange = function () { var f = $('jwwFile').files[0]; $('jwwFile').value = ''; if (f) pickCad(f); };
  $('copy').onclick = function () { if (st.result) { post({ type: 'copy', text: tsv() }); toast(t('copied')); } };
  $('print').onclick = function () { if (st.result) post({ type: 'print' }); };
  $('place').onclick = function () {
    if (!st.result) return;
    post({ type: 'place', name: t(st.mode) + ' — ' + st.file.replace(/\.pdf$/i, '') + ' p' + st.page.page });
  };
  window.fdPlaced = function () { toast(t('placed')); };
  window.fdError = function (text) { toast(text, true); };
  empty('');
  busy(null);
  post({ type: 'ready' });
})();
