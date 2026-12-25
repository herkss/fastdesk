// アンカー数量 (自動): tool/anchor/anchor_count.py を ブラウザ (pdf.js) に移したもの。
// 手順・しきい値は 同じ (tool/anchor/README.md)。正解データとの比較は tool/anchor/anchor_js_test.cjs
//   1. 凡例: 「アンカーボルト」の下の 型番の行 (…型) と「インサ…」の行。記号 = 文字の左の 線の束
//   2. 線の束 = 図形の順番で 続く 小さい線の まとまり (円も 短い線 数百本で 描かれている)
//   3. 範囲 = 通り芯の 文字 (X0…, Y0…) の中心
//   4. 形の比較 (大きさに よらない 32×32): 凸包 IoU − 中の濃さの差 ×0.5 + 線の IoU。点数 ≥ 0.85
//   5. 学習の 見本 (画面で 直した 記号。aiwa の DB): 見本の形とも 比べる。見本 = 記号の形 (大きさ 1 の 線) + その時の 凡例の形。
//      新しい図面では 見本の 凡例の形が 同じ 凡例の 種類に 足す (種類の 名前ではなく 形で 合わせる)。
//      「アンカーではない」見本 (neg) の方が 良く 合う 記号は 数えない
// ブラウザ: window.aiwaAnchorOpen(PDFのバイト列) → ページ一覧、window.aiwaAnchorCount(ページ, 範囲) → 結果
// JWW・DXF (任意、web/anchor/jww.js・dxf.js): aiwaAnchorJwwOpen(バイト列) → aiwaAnchorCountJww(見本) = 最後に 数えた PDF と 同じ ページ・範囲
// pdf.js (3.11 legacy = Chromium 108 対応) は 初めて使う時に 読み込む
(function (root) {
  'use strict';

  var N = 32;
  var TH0 = 0.85;

  function nf(s) { return String(s).normalize('NFKC'); }
  function compact(s) { return s.replace(/\s+/g, ''); }
  // Python の round (偶数への丸め)
  function rhe(x) {
    var r = Math.round(x);
    if (Math.abs(x % 1) === 0.5 && r % 2 !== 0) r -= 1;
    return r;
  }

  // ── 文字: 横書きの 項目 → 行
  function textItems(pdfjs, page, tc) {
    var vp = page.getViewport({ scale: 1 });
    var out = [];
    tc.items.forEach(function (it) {
      if (!it.str || !it.str.trim()) return;
      var t = pdfjs.Util.transform(vp.transform, it.transform);
      // 縦書き・回転は 使わない。ほんの 少し 傾いた 文字 (0.5° 未満) は 横書き: S図 構造図 Part1 -4 の 通り芯
      // 「Y0」「Y1」 だけ 0.1° 傾いて いて、範囲が Y2 から に なり 下が 切れた (2026-12-25 利用者の 指摘)
      if (t[0] <= 0 || Math.abs(t[1]) > 0.01 * t[0] || Math.abs(t[2]) > 0.01 * Math.abs(t[3])) return;
      var size = Math.abs(t[3]);
      var w = it.width * (vp.scale || 1);
      out.push({ t: nf(it.str), x0: t[4], x1: t[4] + w, y0: t[5] - 0.9 * size, y1: t[5] + 0.2 * size, base: t[5], size: size });
    });
    return out;
  }

  function textLines(items) {
    var s = items.slice().sort(function (a, b) { return a.base - b.base || a.x0 - b.x0; });
    var lines = [];
    var cur = null;
    s.forEach(function (it) {
      if (cur && Math.abs(it.base - cur.base) < 0.5 * it.size && it.x0 - cur.x1 < 2 * it.size && it.x0 >= cur.x0) {
        cur.t += ' ' + it.t;
        cur.x1 = Math.max(cur.x1, it.x1);
        cur.y0 = Math.min(cur.y0, it.y0);
        cur.y1 = Math.max(cur.y1, it.y1);
        return;
      }
      cur = { t: it.t, x0: it.x0, x1: it.x1, y0: it.y0, y1: it.y1, base: it.base, size: it.size };
      lines.push(cur);
    });
    return lines;
  }

  // 通り芯の 文字 → 名前 (「X6.」と 小さい「5」が 分かれていれば つなぐ)
  function axisMarks(items0) {
    var out = [];
    // 「X0 X0」 = 1 つの 文字に 通り芯 名が 空白で 並ぶ (455631.pdf p6、X0〜X4・X6〜X9) → 文字の 位置で 分ける
    var items = [];
    items0.forEach(function (it) {
      var raw = it.t, toks = raw.trim().split(/\s+/);
      if (toks.length < 2 || !toks.every(function (k) { return /^[XY]\d+(\.\d*)?$/.test(k); })) { items.push(it); return; }
      var cw = (it.x1 - it.x0) / raw.length, at = 0;
      toks.forEach(function (k) {
        var i = raw.indexOf(k, at);
        at = i + k.length;
        items.push(Object.assign({}, it, { t: k, x0: it.x0 + i * cw, x1: it.x0 + at * cw }));
      });
    });
    items.forEach(function (it) {
      var n = compact(it.t);
      if (!/^[XY]\d+(\.\d*)?$/.test(n)) return;
      if (/\.$/.test(n)) {
        var d = items.find(function (o) {
          var c = (o.x0 + o.x1) / 2;
          return /^\d$/.test(compact(o.t)) && c >= it.x0 && c <= it.x1 + 2 && Math.abs(o.base - it.base) < it.size;
        });
        if (!d) return;
        n += compact(d.t);
      }
      out.push({ name: n, r: it });
    });
    return out;
  }

  function axisNames(marks, c) {
    var seen = {};
    marks.forEach(function (m) { if (m.name[0] === c) seen[m.name] = true; });
    return Object.keys(seen).sort(function (a, b) { return parseFloat(a.slice(1)) - parseFloat(b.slice(1)); });
  }

  function cx(r) { return (r.x0 + r.x1) / 2; }
  function cy(r) { return (r.y0 + r.y1) / 2; }

  // スリーブ算出 (2026-11-11 利用者の要望): 「配管スリーブ凡例」の 下の
  //   「・◇ －125φ (補強筋有り)」(記号 = 「－125φ」の 左)、「■ :区画貫通処理 / 耐火ﾈｵｽﾘｰﾌﾞIRNS-…」、「⊗ :VU管(補強土間用)」
  // 数える スリーブ (2026-11-20 利用者の要望): 125・100・75・50・40φ と 水抜き だけ。凡例に あっても ボイド・他の 口径・
  // 区画貫通・VU管 (土間スラブ 補強用) は 数えない (記号の 見分けには 使って、結果から 外す)
  var SLEEVE_DIAS = [125, 100, 75, 50, 40];
  function sleeveCounted(kind, label) {
    if (kind === '水抜き') return true;
    if (/ボイド|ﾎﾞｲﾄﾞ/.test(label || '')) return false;
    var m = /^(\d+)φ$/.exec(kind);
    return !!m && SLEEVE_DIAS.indexOf(+m[1]) >= 0;
  }
  function sleeveLegendOf(items0, lines) {
    // 同じ 文字を 少しずらして 何度も 書いた PDF (太字の 代わり、457911.pdf は 7 回) → 1 つに
    var items = [];
    items0.forEach(function (it) {
      if (!items.some(function (o) { return o.t === it.t && Math.abs(o.x0 - it.x0) < 0.6 * it.size && Math.abs(o.base - it.base) < 0.6 * it.size; })) items.push(it);
    });
    var head = items.find(function (it) { return compact(it.t).indexOf('スリーブ凡例') >= 0; });
    if (!head) return null;
    // 同じ 行で 右の 文字 (ラベル)
    function rowText(r) {
      return items.filter(function (o) { return Math.abs(o.base - r.base) < 0.5 * r.size && o.x0 >= r.x0 - 0.5 && o.x0 < r.x0 + 80; })
        .sort(function (a, b) { return a.x0 - b.x0; }).map(function (o) { return compact(o.t); }).join('');
    }
    var leg = [];
    function inBox(it, dx, dy) { return it.y0 > head.y0 && it.y0 < head.y0 + dy && it.x0 > head.x0 - 30 && it.x0 < head.x0 + dx; }
    items.forEach(function (it) {
      var t = compact(it.t);
      var m = /(\d+)φ/.exec(t);
      if (m && inBox(it, 140, 90)) {
        var kind = m[1] + 'φ';
        if (leg.some(function (e) { return e.kind === kind; })) return;
        // 「－」が 別の 文字 (－ 75φ) なら 左へ 広げる
        var r = { x0: it.x0, x1: it.x1, y0: it.y0, y1: it.y1, base: it.base, size: it.size };
        items.forEach(function (o) {
          if (o !== it && /^[－\-ー―]$/.test(compact(o.t)) && Math.abs(o.base - it.base) < 0.5 * it.size && o.x1 <= it.x0 + 0.5 && it.x0 - o.x1 < 2.5 * it.size) r.x0 = Math.min(r.x0, o.x0);
        });
        var label = rowText(r).replace(/^[・･]/, '').replace(/^[－\-ー―]/, '');
        if (/水抜/.test(label)) kind = '水抜き';
        if (leg.some(function (e) { return e.kind === kind; })) return;
        leg.push({ kind: kind, label: label, r: r, skip: !sleeveCounted(kind, label) });
        return;
      }
      // 「水抜き」 (口径が 無い 行): 記号は 行の いちばん 左の 文字の 左
      if (/水抜/.test(t) && inBox(it, 140, 110)) {
        var row = items.filter(function (o) { return Math.abs(o.base - it.base) < 0.5 * it.size && o.x0 <= it.x0 + 0.5 && it.x0 - o.x0 < 80; });
        if (row.some(function (o) { return /\d+φ/.test(compact(o.t)); }) || leg.some(function (e) { return e.kind === '水抜き'; })) return;
        var r0 = row.reduce(function (a, o) { return o.x0 < a.x0 ? o : a; }, it);
        var rr = { x0: r0.x0, x1: it.x1, y0: it.y0, y1: it.y1, base: it.base, size: it.size };
        leg.push({ kind: '水抜き', label: rowText(rr).replace(/^[・･:：]/, ''), r: rr });
        return;
      }
      if (t.indexOf('区画貫通') >= 0 && inBox(it, 260, 110)) {
        // 下の 行の 型番 (IRNS-100 …)
        var names = [];
        items.forEach(function (o) {
          var n = /IRNS-?\d+/.exec(compact(o.t));
          var v = n && n[0].replace('IRNS', '').replace('-', '');
          if (n && o.y0 > it.y0 && o.y0 < it.y0 + 4.5 * it.size && o.x0 > it.x0 - 5 && o.x0 < it.x0 + 120 && names.indexOf(v) < 0) names.push(v);
        });
        names.sort(function (a, b) { return b - a; });
        var kind2 = '区画貫通' + (names.length ? '(IRNS-' + names.join('・') + ')' : (leg.filter(function (e) { return /^区画/.test(e.kind); }).length + 1));
        if (!leg.some(function (e) { return e.kind === kind2; })) leg.push({ kind: kind2, label: kind2, r: it, block: true, skip: true });
        return;
      }
      if (/VU管/.test(t) && inBox(it, 260, 140)) {
        if (!leg.some(function (e) { return e.kind === 'VU管'; })) leg.push({ kind: 'VU管', label: t.replace(/^[:：]/, ''), r: it, vu: true, skip: true });
      }
    });
    leg.sort(function (a, b) { return a.r.y0 - b.r.y0 || a.r.x0 - b.r.x0; });
    return leg.length ? leg : null;
  }

  // 文字の スリーブ (2026-11-11 利用者の要望): 記号の 凡例 が 無く、平面に「台所100φ」「ガス50φ(-230)」と 書いた 図面。
  //   文字 1 つ = スリーブ 1 つ。縦書き・回転も 使う。「給水」「100」「φ」と 分かれた 文字 (441260-3.pdf) は 続きを つなぐ。
  //   同じ 文字を 少しずらして 何度も 書いた (太字の 代わり) は 1 つ。戻り値 [{ t, kind, x, y, size }] (x, y = 文字の 中心)
  function sleeveTexts(pdfjs, page, tc) {
    var vp = page.getViewport({ scale: 1 });
    var it = [];
    tc.items.forEach(function (o) {
      if (!o.str || !o.str.trim()) return;
      var t = pdfjs.Util.transform(vp.transform, o.transform);
      var sz = Math.hypot(t[2], t[3]), a = Math.hypot(t[0], t[1]);
      if (!(sz > 0) || !(a > 0)) return;
      var ux = t[0] / a, uy = t[1] / a; // 文字の 向き
      var w = o.width * (vp.scale || 1);
      it.push({ t: nf(o.str).replace(/\s+/g, ''), x: t[4], y: t[5], ux: ux, uy: uy, w: w, size: sz, next: null, prev: null });
    });
    return sleeveTextsOf(it);
  }

  // JWW の 文字 → スリーブの 文字 (PDF pt。T = 図面の mm → PDF pt)。459371-スリーブ図.jww (2026-11-12): 以前は PDF の 文字を そのまま 使っていた
  function jwwSleeveTexts(doc, T) {
    var it = [];
    doc.ents.forEach(function (e) {
      if (e.t !== 'T' || !e.s || !String(e.s).trim()) return;
      var a = T(e.x1, e.y1), b = T(e.x2, e.y2);
      var h = T(e.x1 - Math.sin(e.ang * Math.PI / 180) * e.sy, e.y1 + Math.cos(e.ang * Math.PI / 180) * e.sy); // 文字の 上
      var w = Math.hypot(b[0] - a[0], b[1] - a[1]), size = Math.hypot(h[0] - a[0], h[1] - a[1]);
      if (!(size > 0)) return;
      var ux = w > 0 ? (b[0] - a[0]) / w : Math.cos(e.ang * Math.PI / 180), uy = w > 0 ? (b[1] - a[1]) / w : -Math.sin(e.ang * Math.PI / 180);
      it.push({ t: nf(String(e.s)).replace(/\s+/g, ''), x: a[0], y: a[1], ux: ux, uy: uy, w: w, size: size, next: null, prev: null });
    });
    return sleeveTextsOf(it);
  }

  // スリーブの 文字を そろえる: 全角の 数字 → 半角 (NFKC)、空白を 除く、「φ１２５」(φ が 前) → 「125φ」
  // (2026-12-19 461559-2.pdf「スリーブ φ１２５」「強電スリーブ φ５０」が 1 つも 数えられなかった)
  function normSleeve(t) {
    var s = String(t).replace(/[ϕΦ⌀]/g, 'φ');
    if (s.normalize) s = s.normalize('NFKC');
    s = s.replace(/[ϕΦ⌀]/g, 'φ').replace(/\s+/g, '');
    // 縦書きで 逆に つながった「φ125スリーブ」→「スリーブ125φ」
    var m = /^φ(\d{2,3})([^\d()（）]+)$/.exec(s);
    if (m) return m[2] + m[1] + 'φ';
    return s.replace(/^([^\d]*?)φ(\d{2,3})(?!\d)/, '$1$2φ');
  }

  // 文字の 項目 {t, x, y (基線の 始め), ux, uy (向き), w (長さ), size} → スリーブの 文字 (用途 + 口径 + φ)
  function sleeveTextsOf(it) {
    it = it.filter(function (o) { return o.t; });
    // 続き: 向きが 同じで、終わりの すぐ 後 (文字の 大きさの 0.25 倍 以内) に 始まる
    var G = 20, grid = {};
    function key(x, y) { return Math.floor(x / G) + ',' + Math.floor(y / G); }
    it.forEach(function (o, i) { var k = key(o.x, o.y); (grid[k] = grid[k] || []).push(i); });
    it.forEach(function (o) {
      var ex = o.x + o.ux * o.w, ey = o.y + o.uy * o.w, best = null;
      var gx = Math.floor(ex / G), gy = Math.floor(ey / G);
      for (var dx = -1; dx <= 1; dx++) for (var dy = -1; dy <= 1; dy++) (grid[(gx + dx) + ',' + (gy + dy)] || []).forEach(function (j) {
        var q = it[j];
        if (q === o || q.prev || Math.abs(q.ux - o.ux) > 0.02 || Math.abs(q.uy - o.uy) > 0.02 || Math.abs(q.size - o.size) > 0.2 * o.size) return;
        var vx = q.x - ex, vy = q.y - ey;
        var along = vx * o.ux + vy * o.uy, perp = Math.abs(-vx * o.uy + vy * o.ux);
        if (along < -0.3 * o.size || along > 0.25 * o.size || perp > 0.3 * o.size) return; // すぐ 続く (隣の ラベルとは つながない)
        if (!best || along < best[0]) best = [along, q];
      });
      if (best) { o.next = best[1]; best[1].prev = o; }
    });
    var out = [], skipped = [];
    it.forEach(function (o) {
      if (o.prev) return;
      var t = '', q = o, end = o, n = 0;
      while (q && n++ < 12) { t += q.t; end = q; q = q.next; }
      // 形が 合わず 数えない「…125φ…」 (数える 口径) → 人が 確かめる (2026-12-09: 「11/30追加/幹線125φ」が 黙って 漏れた)
      function skip() {
        var dm = /(\d{2,3})\s*φ/.exec(normSleeve(t));
        if (!dm || !sleeveCounted(dm[1] + 'φ')) return;
        var len0 = (end.x + end.ux * end.w - o.x) * o.ux + (end.y + end.uy * end.w - o.y) * o.uy;
        var sx = o.x + o.ux * len0 / 2 + o.uy * 0.4 * o.size, sy = o.y + o.uy * len0 / 2 - o.ux * 0.4 * o.size;
        if (skipped.some(function (p) { return p.t === t && Math.abs(p.x - sx) < 0.6 * o.size && Math.abs(p.y - sy) < 0.6 * o.size; })) return;
        skipped.push({ t: t, kind: dm[1] + 'φ', x: sx, y: sy, size: o.size });
      }
      // 用途 (漢字・かな) + 口径 + φ + (管芯の 高さ)。φ が 無い 時は 用途が 要る (寸法の 数字と 分ける)
      var RE = /^([^\d()（）]{1,12}?)?(\d{2,3})(φ)?(\(-?\d+\))?$/, tn = normSleeve(t);
      function bad(m) { return !m || (!m[3] && !m[1]) || (m[1] && !/^[一-龠ぁ-んァ-ヶｦ-ﾟ・･ー々]+$/.test(m[1])); } // 用途は 漢字・かな だけ (「=設計GL+214」は 違う)
      var m = RE.exec(tn);
      // 頭に 変更の メモ「1/30追加/幹線125φ」(461029-suri.pdf X3・Y21、2026-12-09 利用者の 指摘) → 最後の「/」の 後ろで 判定
      if (bad(m) && /[/／]/.test(tn)) m = RE.exec(tn.replace(/^.*[/／]/, ''));
      if (bad(m)) { skip(); return; }
      var d = +m[2];
      if (d < 30 || d > 300) { skip(); return; }
      var water = /水抜/.test(m[1] || '');
      if (!water && !sleeveCounted(d + 'φ', m[1])) return; // 数える 口径 だけ (ボイド・他の 口径は 外す)
      var len = (end.x + end.ux * end.w - o.x) * o.ux + (end.y + end.uy * end.w - o.y) * o.uy;
      // 文字の 中心 (基線から 上へ 0.4 文字)
      var x = o.x + o.ux * len / 2 + o.uy * 0.4 * o.size, y = o.y + o.uy * len / 2 - o.ux * 0.4 * o.size;
      if (out.some(function (p) { return p.t === t && Math.abs(p.x - x) < 0.6 * o.size && Math.abs(p.y - y) < 0.6 * o.size; })) return;
      // 口径で 分ける (用途では ない): 「水抜き75φ」 = 75φ (2026-12-04 利用者)。数えない 口径の 水抜きだけ 「水抜き」
      out.push({ t: t, kind: water && !sleeveCounted(d + 'φ') ? '水抜き' : d + 'φ', use: (m[1] || '').replace(/[・･]$/, ''), x: x, y: y, size: o.size, ends: [o.x, o.y, o.x + o.ux * len, o.y + o.uy * len] });
    });
    out.skipped = skipped;
    return out;
  }

  function legendOf(lines) {
    var head = lines.find(function (l) { return compact(l.t).indexOf('アンカーボルト') >= 0; });
    if (!head) return null;
    var leg = [];
    lines.forEach(function (l) {
      // インサートナット は 凡例の 下の 方 (「大引固定金物 ▼ インサートナット」、441260-3.pdf) にも ある
      if (compact(l.t).indexOf('インサ') >= 0 && l.y0 > head.y0 && l.y0 < head.y0 + 260 && l.x0 > head.x0 - 60 && l.x0 < head.x0 + 160) {
        if (!leg.some(function (e) { return e.kind === 'インサートナット'; })) leg.push({ kind: 'インサートナット', label: compact(l.t), r: l });
        return;
      }
      if (!(l.y0 > head.y0 && l.y0 < head.y0 + 120 && Math.abs(l.x0 - head.x0) < 60)) return;
      var m = /^([A-Z]{1,3}\d{2}[A-Z]?)\s/.exec(l.t);
      var m8 = /^(M\d{1,2})\s+L\s*=/.exec(l.t); // 「▪ M8 L=300」(型 なし、441260-3.pdf)
      if (m && l.t.indexOf('型') >= 0) leg.push({ kind: m[1], label: l.t.replace(/\s+/g, ' '), r: l });
      else if (m8) leg.push({ kind: m8[1], label: l.t.replace(/\s+/g, ' '), r: l });
    });
    leg.sort(function (a, b) { return a.r.y0 - b.r.y0; });
    return leg;
  }

  // ── 線の束 (図形の順番で 続く 小さい線)
  function concat(o, m) {
    return [m[0] * o[0] + m[1] * o[2], m[0] * o[1] + m[1] * o[3], m[2] * o[0] + m[3] * o[2], m[2] * o[1] + m[3] * o[3],
      m[4] * o[0] + m[5] * o[2] + o[4], m[4] * o[1] + m[5] * o[3] + o[5]];
  }

  // 図形の 命令を 順に 受け取り (pdf.js の 命令の まとまりごと。全部を 持たない = 少ない メモリ)、
  // 小さい図形 (10pt 未満) の 線だけを 束に まとめる。draw があれば 範囲の中の 図形を 確認用の図に 描く
  // big = スリーブ (平面の 記号が 大きい ◇ 8×15pt): 図形 18pt 未満・束 20pt まで (アンカーは 10・12)
  function collector(pdfjs, page, draw, big) {
    // Z = 用紙が A3 より 大きい (A2 1684×1191pt = 1.41 倍、460616.pdf p5) と 平面の 記号も その分 大きい (◇ 20.5pt) →
    //     スリーブの 大きさの 決まり (pt) を 掛ける (2026-12-03。A3 以下は 1 = 今まで通り)
    var vp0 = page.getViewport({ scale: 1 });
    var Z = big ? Math.max(1, Math.max(vp0.width, vp0.height) / 1191) : 1;
    var PMAX = big ? 18 * Z : 10, RMAX = big ? 20 * Z : 12;
    var O = pdfjs.OPS;
    var paint = {};
    [O.stroke, O.closeStroke, O.fill, O.eoFill, O.fillStroke, O.eoFillStroke, O.closeFillStroke, O.closeEOFillStroke]
      .forEach(function (k) { paint[k] = true; });
    var fills = {};
    [O.fill, O.eoFill].forEach(function (k) { fills[k] = true; });
    var ctm = page.getViewport({ scale: 1 }).transform.slice();
    var stack = [];
    var path = null;
    var runs = [], cur = null;
    // スリーブ: 薄い 灰の 線は 別に 束ねる (記号が 灰色で 描いてある 図面 438505-8.pdf。どちらを 使うかは 凡例の 色で 決める)
    var lt = { runs: [], cur: null, singles: [] };
    var axis = []; // 短い 縦・横の線 (x0, y0, x1, y1)。記号を 囲む 四角を 探す (⊠ の 四角と × が 別に 描いてある 図面)
    var leads = []; // 色の 線 (スリーブ図の 引出線)
    var lwalls = []; // 薄い 灰の 長い 実線 (文字 方式の 壁厚)
    var walls = []; // 長い (15pt 以上) 縦・横の 実線 (黒・灰)。スリーブの 壁厚 = 平行な 2 本の 間
    var dark = true; // 今の 線の色が 黒・灰
    var light = false; // 今の 線の色が 薄い 灰 (補助線・破線。スリーブでは 記号に 入れない)
    var col = ''; // 今の 線の色 (束ねる 時に 同じ 色だけ。'' = 決めていない = 黒)
    var fwhite = false; // 今の 塗りの 色が 白 (文字の 下の 白い 四角 = 線を 消す、461526-2.pdf → 図にも 白で 描く)
    var cstack = []; // save の 時の 線の色 (dark, light, col, dashed)
    // 今の 線が 破線・一点鎖線 (setDash)。通り芯 (図面を 横切る 一点鎖線) は 壁の 線では ない (460616.pdf p5、2026-12-03)
    var dashed = false;
    function wl(a, b) {
      if (!(dark || light) || dashed) return;
      var dx = Math.abs(b[0] - a[0]), dy = Math.abs(b[1] - a[1]);
      // 大きい 用紙は その分 長く (A2 の「330」の 文字の 箱 17.7pt は 壁では ない、460616.pdf p5)
      // 薄い 灰の 線は 別 (文字 方式の スリーブ図 = 建物を 薄い 灰で 描く、455631.pdf p6)
      if ((dx < 0.05 && dy >= 15 * Z) || (dy < 0.05 && dx >= 15 * Z)) (dark ? path.wl : path.lw).push(a[0], a[1], b[0], b[1]);
    }
    function ax(a, b) {
      var dx = Math.abs(b[0] - a[0]), dy = Math.abs(b[1] - a[1]);
      if ((dx < 0.05 && dy > 0.8 && dy < 12) || (dy < 0.05 && dx > 0.8 && dx < 12)) path.ax.push(a[0], a[1], b[0], b[1]);
    }
    function P(x, y) { return [ctm[0] * x + ctm[2] * y + ctm[4], ctm[1] * x + ctm[3] * y + ctm[5]]; }
    function grow(p) {
      if (p[0] < path.b[0]) path.b[0] = p[0];
      if (p[1] < path.b[1]) path.b[1] = p[1];
      if (p[0] > path.b[2]) path.b[2] = p[0];
      if (p[1] > path.b[3]) path.b[3] = p[1];
    }
    function close() { if (cur && cur.seg.length >= 8) runs.push(cur); cur = null; } // 線 2 本以上
    // 薄い 灰の 束に 切り替えて emit (runs・cur・singles を 入れ替える)
    function emitLight(r, seg) {
      var a = runs, b = cur, c = singles;
      runs = lt.runs; cur = lt.cur; singles = lt.singles;
      emit(r, seg);
      lt.runs = runs; lt.cur = cur; lt.singles = singles;
      runs = a; cur = b; singles = c;
    }
    // 線の束 (図形の順番で 続く 小さい線)。tool/anchor/anchor_count.py と同じ
    var singles = []; // スリーブ: 線 1 本の 図形 (後で 位置で まとめる。▽ の 3 辺が 1 本ずつ 離れた 順に 描いてある、457911.pdf)
    function emit(r, seg) {
      if (big && seg.length === 4 && r[2] - r[0] < PMAX && r[3] - r[1] < PMAX) singles.push({ bb: r.slice(), seg: seg.slice(), c: col });
      // スリーブ: 記号の 途中に 引出線 (長い線) が 描いてある (◇ の 半分ずつ、457911.pdf) → 長い 線では 切らない
      if (!(r[2] - r[0] < PMAX && r[3] - r[1] < PMAX) || !seg.length) { if (!big || !seg.length) close(); return; }
      if (cur) {
        var bb = cur.bb;
        var u = [Math.min(bb[0], r[0]), Math.min(bb[1], r[1]), Math.max(bb[2], r[2]), Math.max(bb[3], r[3])];
        var near = r[0] <= bb[2] + 1 && r[2] >= bb[0] - 1 && r[1] <= bb[3] + 1 && r[3] >= bb[1] - 1;
        if (near && u[2] - u[0] <= RMAX && u[3] - u[1] <= RMAX) {
          cur.bb = u;
          if (cur.c !== col) cur.c = '*'; // 色が 混ざった 束
          for (var i = 0; i < seg.length; i++) cur.seg.push(seg[i]);
          return;
        }
        close();
      }
      cur = { bb: r.slice(), seg: seg, c: col };
    }
    function feed(fnArray, argsArray) {
      for (var i = 0; i < fnArray.length; i++) {
        var fn = fnArray[i], a = argsArray[i];
        if (fn === O.setStrokeRGBColor) {
          var r = a[0], gg = a[1], bl = a[2];
          if (typeof a[0] === 'string') { var h = parseInt(a[0].slice(1), 16); r = h >> 16; gg = (h >> 8) & 255; bl = h & 255; }
          col = Math.max(r, gg, bl) < 40 ? '' : r + ',' + gg + ',' + bl;
          dark = Math.max(r, gg, bl) < 160 && Math.max(r, gg, bl) - Math.min(r, gg, bl) < 40;
          light = Math.max(r, gg, bl) >= 110 && Math.max(r, gg, bl) < 235 && Math.max(r, gg, bl) - Math.min(r, gg, bl) < 40;
        } else if (fn === O.setStrokeGray) { dark = a[0] < 0.63; light = a[0] >= 0.43 && a[0] < 0.92; col = a[0] < 0.16 ? '' : 'g' + a[0]; }
        else if (fn === O.setFillRGBColor) {
          var fr = a[0], fg = a[1], fb = a[2];
          if (typeof a[0] === 'string') { var fh = parseInt(a[0].slice(1), 16); fr = fh >> 16; fg = (fh >> 8) & 255; fb = fh & 255; }
          fwhite = Math.min(fr, fg, fb) >= 245;
        } else if (fn === O.setFillGray) fwhite = a[0] >= 0.96;
        // 線の色も save・restore で 戻す (460225.pdf: 灰の 線は save の 中で 色を 決め、黒の 記号は 色を 決めない = 戻った 黒)
        else if (fn === O.setDash) dashed = !!(a && a[0] && a[0].some(function (v) { return v > 0; }));
        if (fn === O.save) { stack.push(ctm.slice()); cstack.push([dark, light, col, dashed, fwhite]); }
        else if (fn === O.restore) { ctm = stack.pop() || ctm; var cs = cstack.pop(); if (cs) { dark = cs[0]; light = cs[1]; col = cs[2]; dashed = cs[3]; fwhite = cs[4]; } }
        else if (fn === O.transform) ctm = concat(ctm, a);
        else if (fn === O.paintFormXObjectBegin) { stack.push(ctm.slice()); if (a && a[0]) ctm = concat(ctm, a[0]); }
        else if (fn === O.paintFormXObjectEnd) ctm = stack.pop() || ctm;
        else if (fn === O.constructPath) {
          if (!path) path = { seg: [], ax: [], wl: [], lw: [], cmd: draw ? [] : null, b: [Infinity, Infinity, -Infinity, -Infinity], n: 0, cur: null, start: null };
          var ops = a[0], v = a[1], j = 0;
          for (var k = 0; k < ops.length; k++) {
            var op = ops[k], p, c1, c2;
            if (op === O.moveTo) {
              p = P(v[j], v[j + 1]); j += 2; path.cur = p; path.start = p; grow(p); path.n++;
              if (path.cmd) path.cmd.push(0, p[0], p[1]);
            } else if (op === O.lineTo) {
              p = P(v[j], v[j + 1]); j += 2;
              if (path.cur) { path.seg.push(path.cur[0], path.cur[1], p[0], p[1]); ax(path.cur, p); wl(path.cur, p); }
              path.cur = p; grow(p); path.n++;
              if (path.cmd) path.cmd.push(1, p[0], p[1]);
            } else if (op === O.curveTo || op === O.curveTo2 || op === O.curveTo3) {
              if (op === O.curveTo) { c1 = P(v[j], v[j + 1]); c2 = P(v[j + 2], v[j + 3]); p = P(v[j + 4], v[j + 5]); j += 6; }
              else if (op === O.curveTo2) { c1 = path.cur || P(v[j], v[j + 1]); c2 = P(v[j], v[j + 1]); p = P(v[j + 2], v[j + 3]); j += 4; }
              else { c1 = P(v[j], v[j + 1]); p = P(v[j + 2], v[j + 3]); c2 = p; j += 4; }
              if (path.cur) path.seg.push(path.cur[0], path.cur[1], p[0], p[1]);
              grow(c1); grow(c2); grow(p); path.cur = p; path.n++;
              if (path.cmd) path.cmd.push(2, c1[0], c1[1], c2[0], c2[1], p[0], p[1]);
            } else if (op === O.rectangle) {
              var r0 = P(v[j], v[j + 1]), r1 = P(v[j] + v[j + 2], v[j + 1] + v[j + 3]); j += 4;
              var x0 = Math.min(r0[0], r1[0]), x1 = Math.max(r0[0], r1[0]), y0 = Math.min(r0[1], r1[1]), y1 = Math.max(r0[1], r1[1]);
              path.seg.push(x0, y0, x1, y0, x1, y0, x1, y1, x1, y1, x0, y1, x0, y1, x0, y0);
              ax([x0, y0], [x1, y0]); ax([x1, y0], [x1, y1]); ax([x1, y1], [x0, y1]); ax([x0, y1], [x0, y0]);
              grow([x0, y0]); grow([x1, y1]); path.cur = [x0, y0]; path.start = path.cur; path.n++;
              if (path.cmd) path.cmd.push(0, x0, y0, 1, x1, y0, 1, x1, y1, 1, x0, y1, 3);
            } else if (op === O.closePath) { // 閉じる線は 束に 足さない (PyMuPDF と同じ)。図には 描く
              if (path.cur && path.start) ax(path.cur, path.start);
              // スリーブ: ▽ の 底辺を 閉じる線で 描く 図面 (457911.pdf) → 足す
              if (big && path.cur && path.start && (path.cur[0] !== path.start[0] || path.cur[1] !== path.start[1])) path.seg.push(path.cur[0], path.cur[1], path.start[0], path.start[1]);
              path.cur = path.start;
              if (path.cmd) path.cmd.push(3);
            }
          }
        } else if (paint[fn]) {
          if (path && path.n) {
            for (var q = 0; q < path.ax.length; q++) axis.push(path.ax[q]);
            if (!fills[fn]) for (var w = 0; w < path.wl.length; w++) walls.push(path.wl[w]);
            if (!fills[fn]) for (var w2 = 0; w2 < path.lw.length; w2++) lwalls.push(path.lw[w2]);
            // 色の 線 (引出線・文字 方式の スリーブの 四角) → 文字から 四角を たどる (455631.pdf p6)
            if (big && !fills[fn] && col && col !== '*' && col[0] !== 'g' && !dark && !light) for (var w3 = 0; w3 < path.seg.length; w3++) leads.push(path.seg[w3]);
            if (!(big && light && !fills[fn])) emit(path.b, path.seg); // スリーブ: 薄い 灰の 線は 記号では ない (別の 束)
            else emitLight(path.b, path.seg);
            if (draw) draw(path.cmd, path.b, fills[fn] ? (fwhite ? 'white' : true) : false);
          }
          path = null;
        } else if (fn === O.endPath) path = null;
      }
    }
    return {
      feed: feed,
      done: function () {
        close();
        var out = finish(runs, singles);
        if (big) {
          if (lt.cur && lt.cur.seg.length >= 8) lt.runs.push(lt.cur);
          out.light = finish(lt.runs, lt.singles);
        }
        out.axis = axis; out.walls = walls; out.lwalls = lwalls; out.leads = leads; out.pz = Z;
        return out;
      },
    };
    function finish(runs, singles) {
        // スリーブ: 線 1 本の 図形を 位置で まとめた 束も 足す (合わせて 15.5pt まで。同じ 記号の 重なりは 後で 1 つ)
        var out = runs;
        // 記号の 大きさ (10〜15.5pt、線 3〜40 本) だけ (斜線・破線の 欠片の かたまりは 入れない)
        // 今までの 束と 重なる ものは 入れない (同じ 線が 2 回 入ると 合わせた 時に 消える)
        if (big) {
          var extra = clusterRuns(noDash(singles), 15.5 * Z).filter(function (u) { return u.seg.length >= 12 && u.seg.length <= 160 && size(u) >= 10 * Z; });
          var gone = new Set();
          extra.forEach(function (u) {
            var over = [];
            runs.forEach(function (r, i) {
              // 違う 色 だけの 束 (459819.pdf p7: ▽ の 先の 緑の 区画貫通) とは 重なっても よい
              if (r.c !== undefined && r.c !== '*' && r.c !== u.c) return;
              if (!gone.has(i) && r.bb[0] < u.bb[2] - 0.5 && r.bb[2] > u.bb[0] + 0.5 && r.bb[1] < u.bb[3] - 0.5 && r.bb[3] > u.bb[1] + 0.5) over.push(i);
            });
            // 重なる 束が 全部 中に あって 線の 数も 多くない (= 同じ 記号の 欠片。◈ の 塗りが 離れた 順に 描いてある) → 置き換える
            var inside = over.every(function (i) {
              var r = runs[i].bb;
              return r[0] >= u.bb[0] - 0.5 && r[2] <= u.bb[2] + 0.5 && r[1] >= u.bb[1] - 0.5 && r[3] <= u.bb[3] + 0.5;
            });
            var n = over.reduce(function (a, i) { return a + runs[i].seg.length; }, 0);
            if (!over.length || (inside && n <= u.seg.length)) { over.forEach(function (i) { gone.add(i); }); out.push(u); }
          });
          if (gone.size) {
            var keep2 = out.filter(function (r, i) { return !gone.has(i); });
            keep2.axis = out.axis; out = keep2;
          }
          // 線 1 本ずつの 閉じた 形 (端が つながる 3〜8 本) も 足す。記号が 隣の 四角に 重なって 位置では 分けられない
          // (460225.pdf p6: ◇ の 左の 角が 区画貫通の 黒い 四角の 中)。同じ 外形の 束が もう あれば 足さない。
          // 中に 入る 同じ 色の 束 (◇ の 右半分・◈ の 塗り) は 合わせる (同じ 線は 1 回)
          // 破線の 欠片 (通り芯の 一点鎖線) は 形の 中に あっても 合わせない (461388-2.pdf p2 X6・Y4 の ▷ を 一点鎖線が 横切る)
          var nd = new Set(noDash(out)), dash = new Set(out.filter(function (r) { return !nd.has(r); }));
          var isDash = function (r) { return dash.has(r); };
          closedLoops(singles, Z).forEach(function (u) {
            var near = function (a, b, e) { return Math.abs(a[0] - b[0]) < e && Math.abs(a[1] - b[1]) < e && Math.abs(a[2] - b[2]) < e && Math.abs(a[3] - b[3]) < e; };
            if (out.some(function (r) { return near(r.bb, u.bb, 0.6); })) return;
            var ins = [];
            out.forEach(function (r, i) {
              if (r.c !== undefined && r.c !== '*' && r.c !== u.c) return;
              if (isDash(r)) return;
              if (r.bb[0] >= u.bb[0] - 0.3 && r.bb[2] <= u.bb[2] + 0.3 && r.bb[1] >= u.bb[1] - 0.3 && r.bb[3] <= u.bb[3] + 0.3) ins.push(i);
            });
            var seg = u.seg.slice();
            ins.forEach(function (i) {
              var q = out[i].seg;
              for (var k = 0; k < q.length; k += 4) if (!hasSeg(seg, q[k], q[k + 1], q[k + 2], q[k + 3])) seg.push(q[k], q[k + 1], q[k + 2], q[k + 3]);
            });
            var keep3 = out.filter(function (r, i) { return ins.indexOf(i) < 0; });
            keep3.axis = out.axis; out = keep3;
            out.push({ bb: u.bb, seg: seg, c: u.c });
          });
        }
        return out;
    }
  }

  // ── 形 (大きさに よらない 32×32)
  function line(m, x0, y0, x1, y1) { // cv2.line (8 連結、太さ 1)
    var dx = Math.abs(x1 - x0), dy = -Math.abs(y1 - y0), sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1, e = dx + dy;
    for (;;) {
      if (x0 >= 0 && x0 < N && y0 >= 0 && y0 < N) m[y0 * N + x0] = 1;
      if (x0 === x1 && y0 === y1) break;
      var e2 = 2 * e;
      if (e2 >= dy) { e += dy; x0 += sx; }
      if (e2 <= dx) { e += dx; y0 += sy; }
    }
  }

  function hullMask(m) {
    var pts = [];
    for (var y = 0; y < N; y++) for (var x = 0; x < N; x++) if (m[y * N + x]) pts.push([x, y]);
    var hm = new Uint8Array(N * N);
    if (!pts.length) return hm;
    pts.sort(function (a, b) { return a[0] - b[0] || a[1] - b[1]; });
    function cross(o, a, b) { return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0]); }
    var lo = [], up = [];
    pts.forEach(function (p) { while (lo.length >= 2 && cross(lo[lo.length - 2], lo[lo.length - 1], p) <= 0) lo.pop(); lo.push(p); });
    for (var i = pts.length - 1; i >= 0; i--) { var p = pts[i]; while (up.length >= 2 && cross(up[up.length - 2], up[up.length - 1], p) <= 0) up.pop(); up.push(p); }
    var h = lo.slice(0, -1).concat(up.slice(0, -1));
    if (h.length < 3) {
      if (h.length === 1) hm[h[0][1] * N + h[0][0]] = 1;
      else line(hm, h[0][0], h[0][1], h[1][0], h[1][1]);
      return hm;
    }
    for (var yy = 0; yy < N; yy++) for (var xx = 0; xx < N; xx++) {
      var ok = true;
      for (var k = 0; k < h.length && ok; k++) if (cross(h[k], h[(k + 1) % h.length], [xx, yy]) < -1e-9) ok = false;
      if (ok) hm[yy * N + xx] = 1;
    }
    return hm;
  }

  var GK = (function () { // cv2.getGaussianKernel(21, 2.5)
    var k = [], s = 0;
    for (var i = 0; i < 21; i++) { k.push(Math.exp(-((i - 10) * (i - 10)) / (2 * 2.5 * 2.5))); s += k[i]; }
    return k.map(function (v) { return v / s; });
  })();
  function refl(i) { // BORDER_REFLECT_101
    while (i < 0 || i >= N) i = i < 0 ? -i : 2 * N - 2 - i;
    return i;
  }

  function sig(run) {
    var bb = run.bb, s = Math.max(bb[2] - bb[0], bb[3] - bb[1], 1e-6);
    var ccx = (bb[0] + bb[2]) / 2, ccy = (bb[1] + bb[3]) / 2;
    var m = new Uint8Array(N * N);
    function f(x) { return rhe((x - ccx) / s * (N - 6) + N / 2); }
    function g(y) { return rhe((y - ccy) / s * (N - 6) + N / 2); }
    var q = run.seg; // 線 = 4 つずつ (x0, y0, x1, y1)
    for (var i = 0; i < q.length; i += 4) line(m, f(q[i]), g(q[i + 1]), f(q[i + 2]), g(q[i + 3]));
    var hm = hullMask(m);
    // 中の濃さ: GaussianBlur(σ 2.5) → 8×8 (4×4 の平均) × 凸包 → 最大で割る
    var tmp = new Float64Array(N * N), bl = new Float64Array(N * N), x, y, k, v;
    for (y = 0; y < N; y++) for (x = 0; x < N; x++) { v = 0; for (k = -10; k <= 10; k++) v += GK[k + 10] * m[y * N + refl(x + k)] * 255; tmp[y * N + x] = v; }
    for (y = 0; y < N; y++) for (x = 0; x < N; x++) { v = 0; for (k = -10; k <= 10; k++) v += GK[k + 10] * tmp[refl(y + k) * N + x]; bl[y * N + x] = v; }
    var d = new Float64Array(64), mx = 0;
    for (y = 0; y < 8; y++) for (x = 0; x < 8; x++) {
      v = 0;
      for (var a = 0; a < 4; a++) for (var b = 0; b < 4; b++) v += bl[(y * 4 + a) * N + x * 4 + b];
      v = hm[y * 4 * N + x * 4] ? v / 16 : 0;
      d[y * 8 + x] = v; if (v > mx) mx = v;
    }
    for (k = 0; k < 64; k++) d[k] /= mx + 1e-6;
    var st = new Uint8Array(N * N);
    for (y = 0; y < N; y++) for (x = 0; x < N; x++) {
      var on = 0;
      for (var dy = -1; dy <= 1 && !on; dy++) for (var dx = -1; dx <= 1 && !on; dx++) {
        var yy = y + dy, xx = x + dx;
        if (yy >= 0 && yy < N && xx >= 0 && xx < N && m[yy * N + xx]) on = 1;
      }
      st[y * N + x] = on;
    }
    // 塗り: 凸包の 中で 線 (太さ 3) が 覆う 割合 (塗り潰し ● = 高い、□ の 枠だけ = 低い)
    var hin = 0, hon = 0, cin = 0, con = 0;
    for (k = 0; k < N * N; k++) if (hm[k]) {
      hin++; if (st[k]) hon++;
      var kx = k % N, ky = (k - kx) / N;
      if (kx >= 11 && kx < 21 && ky >= 11 && ky < 21) { cin++; if (st[k]) con++; } // 真ん中 (◈ = 白い 中 / ◆ = 黒)
    }
    return { hm: hm, d: d, st: st, cov: hin ? hon / hin : 0, cen: cin ? con / cin : 0, seg: q, bb: bb };
  }

  // 細かい 塗り (スリーブの 塗った 凡例 ◈ ◆ の 区別): 64 × 64 に 細い 線で 描き、各行の 左右の 端の 内側 80% が 線に 近い 割合。
  // 32 × 32 (太さ 3) では 斜線で 塗った ◈ が ほぼ 黒に なり ◆ 50φ と 間違えた (459819.pdf p7: ◈ 0.67・凡例 ◈ 0.685・凡例 ◆ 1.00)
  function fineCov(s) {
    if (s.fc != null) return s.fc;
    var q = s.seg, bb = s.bb, G = 64;
    if (!q || !bb) return (s.fc = -1);
    var sz = Math.max(bb[2] - bb[0], bb[3] - bb[1], 1e-6), ox = (sz - (bb[2] - bb[0])) / 2, oy = (sz - (bb[3] - bb[1])) / 2;
    var m = new Uint8Array(G * G);
    for (var i = 0; i < q.length; i += 4) {
      var x0 = (q[i] - bb[0] + ox) / sz * (G - 1), y0 = (q[i + 1] - bb[1] + oy) / sz * (G - 1);
      var x1 = (q[i + 2] - bb[0] + ox) / sz * (G - 1), y1 = (q[i + 3] - bb[1] + oy) / sz * (G - 1);
      var n = Math.ceil(Math.hypot(x1 - x0, y1 - y0) * 2) + 1;
      for (var t = 0; t <= n; t++) m[Math.round(y0 + (y1 - y0) * t / n) * G + Math.round(x0 + (x1 - x0) * t / n)] = 1;
    }
    var inn = 0, on = 0;
    for (var y = 0; y < G; y++) {
      var a = -1, b = -1;
      for (var x = 0; x < G; x++) if (m[y * G + x]) { if (a < 0) a = x; b = x; }
      if (a < 0 || b - a < 6) continue;
      var c = (a + b) / 2, h = (b - a) / 2 * 0.8;
      for (x = Math.ceil(c - h); x <= Math.floor(c + h); x++) {
        inn++;
        var o = 0;
        for (var dy = -1; dy <= 1 && !o; dy++) for (var dx = -1; dx <= 1 && !o; dx++) {
          var yy = y + dy, xx = x + dx;
          if (yy >= 0 && yy < G && xx >= 0 && xx < G && m[yy * G + xx]) o = 1;
        }
        on += o;
      }
    }
    return (s.fc = inn ? on / inn : -1);
  }

  function rot90(a, n) { // np.rot90 (左回り)
    var o = new a.constructor(n * n);
    for (var i = 0; i < n; i++) for (var j = 0; j < n; j++) o[i * n + j] = a[j * n + (n - 1 - i)];
    return o;
  }
  function rotSig(s, t) {
    for (var i = 0; i < t; i++) s = { hm: rot90(s.hm, N), d: rot90(s.d, 8), st: rot90(s.st, N), cov: s.cov, cen: s.cen, seg: s.seg, bb: s.bb, fc: s.fc };
    return s;
  }
  function iou(p, q) {
    var i = 0, u = 0;
    for (var k = 0; k < p.length; k++) { if (p[k] && q[k]) i++; if (p[k] || q[k]) u++; }
    return i / Math.max(u, 1);
  }
  function size(u) { return Math.max(u.bb[2] - u.bb[0], u.bb[3] - u.bb[1]); }

  // 形の 点数 (s = 記号、l = 見本・凡例)
  // covW (スリーブ): 塗りの 割合・真ん中の 割合の 違いを 引く (◈ 75φ 0.91 と ◆ 50φ 1.00 を 分ける。457911.pdf)
  function score(s, l, covW) {
    var mean = 0, diff = 0;
    for (var i = 0; i < 64; i++) { mean += l.d[i]; diff += Math.abs(s.d[i] - l.d[i]); }
    var fill = mean / 64 > 0.6;
    // 塗りの 割合が 凡例より 0.15 より 少なければ 別の 形 (□ の 枠 ≠ ▪、寸法線の ○ ≠ ⊕ = 441260-3.pdf。
    // 正解 5 枚は 0.08 以内。多い 方は 見ない = ⊠ の 中の × を 四角の中の記号 に 分けるため)
    var pen = s.cov != null && l.cov != null && s.cov < l.cov - 0.15 ? 1 : 0;
    var cw = 0;
    if (covW && l.cov > 0.8) {
      // 粗い 塗り・真ん中 + 細かい 塗りの 違い (0.1 まで 見ない。◈ と ◆ は 0.3 違う。粗い 方だけ だと 斜線の ◈ が ◆ に、
      // 細かい 方だけ だと 438505-8.pdf の 小さい 塗った 印 (5pt) が ◆ に なる)
      var fs = fineCov(s), fl = fineCov(l);
      cw = covW * (Math.abs(s.cov - l.cov) + 0.5 * Math.abs((s.cen || 0) - (l.cen || 0)));
      if (fs >= 0 && fl >= 0) cw += covW * 2 * Math.max(0, Math.abs(fs - fl) - 0.1);
    }
    if (covW && Math.abs(s.cov - l.cov) > 0.2) cw += 1; // 塗りが 大きく 違う (◈ ≠ ◇)
    return iou(s.hm, l.hm) - 0.5 * diff / 64 + (fill ? 0 : 0.5 * (iou(s.st, l.st) - 0.5)) - pen - cw;
  }

  // 線 (x0, y0, x1, y1 …) → 束
  function unit(seg) {
    var bb = [Infinity, Infinity, -Infinity, -Infinity];
    for (var i = 0; i < seg.length; i += 2) {
      bb[0] = Math.min(bb[0], seg[i]); bb[1] = Math.min(bb[1], seg[i + 1]);
      bb[2] = Math.max(bb[2], seg[i]); bb[3] = Math.max(bb[3], seg[i + 1]);
    }
    return { bb: bb, seg: seg };
  }
  // 束 → 大きさ 1 の 線 (見本に 保存する形。小数 3 桁)
  function norm(u) {
    var s = Math.max(size(u), 1e-6);
    return u.seg.map(function (v, i) { return Math.round((v - u.bb[i % 2]) / s * 1000) / 1000; });
  }

  // 接する (0.3pt) 図形を まとめる (合わせて lim pt まで)。線 1 本の 図形も 入れ、まとめた後 線 2 本 以上を 束に
  // 破線の 欠片 (縦・横の 15pt 以下の 線 1 本が 同じ 線の 上に 間 0.3〜6pt で 3 つ 以上 並ぶ) を 除く。
  // 記号を 通る 黒い 破線 (外周の 破線) が 位置で まとめる 時に 記号に 入って 形が 変わる (aa.pdf の ◇▽)
  function noDash(items) {
    var key = {}, dash = new Uint8Array(items.length);
    items.forEach(function (u, i) {
      var q = u.seg, h = Math.abs(q[1] - q[3]) < 0.05, v = Math.abs(q[0] - q[2]) < 0.05;
      var len = Math.hypot(q[2] - q[0], q[3] - q[1]);
      if ((!h && !v) || len > 15 || len < 0.3 || q.length > 16) return;
      // 線が 全部 同じ 直線の 上 (破線の 欠片 = 長い 線 + 点)。記号の 一部 (▽ の 上の 辺 …) は 入れない
      for (var m = 4; m < q.length; m += 2) if (h ? Math.abs(q[m + 1] - q[1]) >= 0.05 : Math.abs(q[m] - q[0]) >= 0.05) return;
      var k = (h ? 'h' : 'v') + Math.round((h ? q[1] : q[0]) * 10);
      (key[k] = key[k] || []).push({ i: i, a: h ? Math.min(q[0], q[2]) : Math.min(q[1], q[3]), len: len });
    });
    Object.keys(key).forEach(function (k) {
      // 同じ 破線が ずらして 何回も 重ねて 描いてある (461388-2.pdf p2: 一点鎖線 3 本、5.76pt ずつ) → 欠片を
      //   それぞれ つながる 列 (間 0.3〜6pt) に 分けて 見る (前は 重なりで 列が 切れて 破線と 分からず、◇ の 下の 角に くっついた)
      var xs = key[k].sort(function (p, q) { return p.a - q.a; }), runs2 = [];
      xs.forEach(function (o) {
        var run = runs2.filter(function (r) { var p = r[r.length - 1], gap = o.a - (p.a + p.len); return gap >= 0.3 && gap <= 6; })[0]; // 一点鎖線 (長い・点) も
        if (run) run.push(o); else runs2.push([o]);
      });
      runs2.forEach(function (run) { if (run.length >= 3) run.forEach(function (o) { dash[o.i] = 1; }); });
    });
    return items.filter(function (u, i) { return !dash[i]; });
  }

  // 線 (seg) が もう ある (向きは どちらでも)
  function hasSeg(seg, x0, y0, x1, y1) {
    var e = 0.05;
    for (var k = 0; k < seg.length; k += 4) {
      if ((Math.abs(seg[k] - x0) < e && Math.abs(seg[k + 1] - y0) < e && Math.abs(seg[k + 2] - x1) < e && Math.abs(seg[k + 3] - y1) < e) ||
        (Math.abs(seg[k] - x1) < e && Math.abs(seg[k + 1] - y1) < e && Math.abs(seg[k + 2] - x0) < e && Math.abs(seg[k + 3] - y0) < e)) return true;
    }
    return false;
  }
  // 線 1 本の 図形で、端どうしが つながって 閉じた 形 (3〜8 本、どの 角も 2 本、同じ 色、大きさ 4〜15.5pt)
  function closedLoops(items, Z) {
    Z = Z || 1;
    var K = function (x, y) { return Math.round(x * 10) + ',' + Math.round(y * 10); };
    var par = items.map(function (u, i) { return i; }), at = {};
    function root(i) { while (par[i] !== i) i = par[i] = par[par[i]]; return i; }
    items.forEach(function (u, i) {
      var q = u.seg;
      if (q.length !== 4 || (q[0] === q[2] && q[1] === q[3])) return;
      [K(q[0], q[1]), K(q[2], q[3])].forEach(function (k) {
        (at[k] = at[k] || []).forEach(function (j) { if (items[j].c === u.c) par[root(i)] = root(j); });
        at[k].push(i);
      });
    });
    var comp = {};
    items.forEach(function (u, i) { if (u.seg.length === 4) (comp[root(i)] = comp[root(i)] || []).push(i); });
    var out = [];
    Object.keys(comp).forEach(function (r) {
      var ids = comp[r];
      if (ids.length < 3 || ids.length > 8) return;
      var deg = {};
      ids.forEach(function (i) { var q = items[i].seg; [K(q[0], q[1]), K(q[2], q[3])].forEach(function (k) { deg[k] = (deg[k] || 0) + 1; }); });
      var ks = Object.keys(deg);
      if (ks.length !== ids.length || ks.some(function (k) { return deg[k] !== 2; })) return;
      var bb = [Infinity, Infinity, -Infinity, -Infinity], seg = [];
      ids.forEach(function (i) {
        var q = items[i].seg;
        bb = [Math.min(bb[0], q[0], q[2]), Math.min(bb[1], q[1], q[3]), Math.max(bb[2], q[0], q[2]), Math.max(bb[3], q[1], q[3])];
        seg.push(q[0], q[1], q[2], q[3]);
      });
      var u = { bb: bb, seg: seg, c: items[ids[0]].c };
      if (size(u) >= 4 * Z && size(u) <= 15.5 * Z) out.push(u);
    });
    return out;
  }
  function clusterRuns(items, lim) {
    var G = 6, grid = {}, cl = items.map(function (u) { return { bb: u.bb.slice(), seg: u.seg.slice(), c: u.c, dead: false }; });
    function cell(x, y) { return Math.floor(x / G) + ',' + Math.floor(y / G); }
    cl.forEach(function (c, i) { var k = cell((c.bb[0] + c.bb[2]) / 2, (c.bb[1] + c.bb[3]) / 2); (grid[k] = grid[k] || []).push(i); });
    var changed = true, t = 0.3;
    while (changed) {
      changed = false;
      for (var i = 0; i < cl.length; i++) {
        var p = cl[i];
        if (p.dead) continue;
        var gx = Math.floor((p.bb[0] + p.bb[2]) / 2 / G), gy = Math.floor((p.bb[1] + p.bb[3]) / 2 / G);
        for (var dx = -3; dx <= 3; dx++) for (var dy = -3; dy <= 3; dy++) {
          var ids = grid[(gx + dx) + ',' + (gy + dy)];
          if (!ids) continue;
          for (var n = 0; n < ids.length; n++) {
            var j = ids[n], o = cl[j];
            if (j === i || o.dead) continue;
            // 違う 色の 線は 束ねない (459819.pdf p7: 黒の ▽ の 先に 緑の 区画貫通の 斜線)
            if (o.c !== p.c) continue;
            if (o.bb[0] > p.bb[2] + t || o.bb[2] < p.bb[0] - t || o.bb[1] > p.bb[3] + t || o.bb[3] < p.bb[1] - t) continue;
            var u = [Math.min(p.bb[0], o.bb[0]), Math.min(p.bb[1], o.bb[1]), Math.max(p.bb[2], o.bb[2]), Math.max(p.bb[3], o.bb[3])];
            if (u[2] - u[0] > lim || u[3] - u[1] > lim) continue;
            p.bb = u;
            for (var q = 0; q < o.seg.length; q++) p.seg.push(o.seg[q]);
            o.dead = true; changed = true;
          }
        }
      }
    }
    return cl.filter(function (c) { return !c.dead && c.seg.length >= 8; }).map(function (c) { return { bb: c.bb, seg: c.seg, c: c.c }; });
  }

  // ── 1 ページの 文字の情報 (凡例・通り芯)
  function scanText(pdfjs, page, tc) {
    var items = textItems(pdfjs, page, tc);
    var lines = textLines(items);
    var marks = axisMarks(items);
    var title = lines.map(function (l) { return compact(l.t); }).find(function (t) { return /伏図/.test(t) && /【/.test(t); }) || '';
    var leg = legendOf(lines);
    // 確認用の図に 描く 文字 (回転した 寸法の文字も): [文字, 変換行列 (PDF pt、左上が原点)]
    var vp = page.getViewport({ scale: 1 });
    var texts = [];
    tc.items.forEach(function (it) {
      if (it.str && it.str.trim()) texts.push([it.str, pdfjs.Util.transform(vp.transform, it.transform)]);
    });
    return { items: items, lines: lines, marks: marks, legend: leg, sleeve: sleeveLegendOf(items, lines), stext: sleeveTexts(pdfjs, page, tc), title: title, texts: texts, ax: axisNames(marks, 'X'), ay: axisNames(marks, 'Y') };
  }

  // ── 線の 文字 (2026-12-17 利用者の 要望): 印刷 PDF (ezPDF Maker・Excel の PDFMaker) で 図面の 文字が 全部 線に なって いる
  //   (460345-2.pdf = 読める 文字 0) → 文字が 少ない ページだけ、小さい 線の 図形を 字に まとめ、CAD の 字の 形
  //   (通り芯の X・Y・数字・「.」と スリーブの「φ」、460345-2 の 図から 取った) と 比べて 読む。読めた
  //   通り芯 (X0・Y5.5 …) と「φ125」(→「スリーブ125φ」= 文字 方式の スリーブ) だけを 普通の 文字として 足す。
  //   字の 形は 字の 箱に 合わせて (縦横 別に) 比べる (ラベルの 数字は 通り芯より 細い)。かな・漢字は 読まない
  var STROKE_FONT = {"0":[[0.39,[[0.3,1,0.65,1],[0.65,1,1,0.82],[1,0.82,1,0.18],[1,0.18,0.65,0],[0.65,0,0.3,0],[0.3,0,0,0.18],[0,0.18,0,0.82],[0,0.82,0.3,1]]],[0.4,[[0.35,1,0.7,1],[0.7,1,1,0.84],[1,0.84,1,0.16],[1,0.16,0.7,0],[0.7,0,0.35,0],[0.35,0,0,0.16],[0,0.16,0,0.84],[0,0.84,0.35,1]]]],"1":[[0.25,[[0,0.98,1,0.98],[1,0.98,1,1],[0.46,0.98,0.46,0],[0.46,0,0,0.17],[0,0.17,0,0.19]]],[0.28,[[0,0.98,1,0.98],[1,0.98,1,1],[0.5,0.98,0.5,0],[0.5,0,0,0.16],[0,0.16,0,0.18]]]],"2":[[0.51,[[0,0.16,0.23,0],[0.23,0,0.77,0],[0.77,0,1,0.16],[1,0.16,1,0.33],[1,0.33,0.77,0.49],[0.77,0.49,0.23,0.49],[0.23,0.49,0,0.67],[0,0.67,0,0.98],[0,0.98,1,0.98],[1,0.98,1,1]]],[0.52,[[0,0.17,0.22,0],[0.22,0,0.74,0],[0.74,0,1,0.17],[1,0.17,1,0.33],[1,0.33,0.74,0.5],[0.74,0.5,0.22,0.5],[0.22,0.5,0,0.65],[0,0.65,0,0.98],[0,0.98,1,0.98],[1,0.98,1,1]]]],"3":[[0.52,[[0,0.16,0.23,0],[0.23,0,0.77,0],[0.77,0,1,0.16],[1,0.16,1,0.32],[1,0.32,0.77,0.5],[0.77,0.5,0.5,0.5],[0.5,0.5,0.5,0.52],[0.77,0.5,1,0.66],[1,0.66,1,0.84],[1,0.84,0.77,1],[0.77,1,0.23,1],[0.23,1,0,0.84],[0,0.84,0,0.86]]],[0.53,[[0,0.18,0.26,0],[0.26,0,0.74,0],[0.74,0,1,0.18],[1,0.18,1,0.33],[1,0.33,0.74,0.51],[0.74,0.51,0.48,0.51],[0.48,0.51,0.48,0.53],[0.74,0.51,1,0.67],[1,0.67,1,0.82],[1,0.82,0.74,1],[0.74,1,0.26,1],[0.26,1,0,0.82],[0,0.82,0,0.84]]]],"4":[[0.51,[[0.77,1,0.77,0],[0.77,0,0,0.67],[0,0.67,1,0.67],[1,0.67,1,0.69]]],[0.53,[[0.74,1,0.74,0],[0.74,0,0,0.67],[0,0.67,1,0.67],[1,0.67,1,0.69]]]],"5":[[0.51,[[0,0.82,0.23,1],[0.23,1,0.77,1],[0.77,1,1,0.82],[1,0.82,1,0.49],[1,0.49,0.77,0.33],[0.77,0.33,0,0.33],[0,0.33,0,0],[0,0,1,0],[1,0,1,0.02]]],[0.53,[[0,0.82,0.22,1],[0.22,1,0.74,1],[0.74,1,1,0.82],[1,0.82,1,0.49],[1,0.49,0.74,0.33],[0.74,0.33,0,0.33],[0,0.33,0,0],[0,0,1,0],[1,0,1,0.02]]]],"6":[[0.52,[[0,0.5,0.77,0.5],[0.77,0.5,1,0.68],[1,0.68,1,0.84],[1,0.84,0.77,1],[0.77,1,0.23,1],[0.23,1,0,0.84],[0,0.84,0,0.34],[0,0.34,0.5,0],[0.5,0,0.77,0],[0.77,0,0.77,0.02]]]],"7":[[0.51,[[0,0,1,0],[1,0,0.23,0.98],[0.23,0.98,0.23,1]]],[0.52,[[0,0,1,0],[1,0,0.26,0.98],[0.26,0.98,0.26,1]]]],"8":[[0.5,[[0.23,0.98,0.77,0.98],[0.77,0.98,1,0.83],[1,0.83,1,0.65],[1,0.65,0.77,0.5],[0.77,0.5,0.23,0.5],[0.23,0.5,0,0.33],[0,0.33,0,0.17],[0,0.17,0.23,0],[0.23,0,0.77,0],[0.77,0,1,0.17],[1,0.17,1,0.33],[1,0.33,0.77,0.5],[0.77,0.5,0.77,0.52],[0.23,0.5,0,0.65],[0,0.65,0,0.83],[0,0.83,0.23,0.98],[0.23,0.98,0.23,1]]]],"9":[[0.51,[[0.23,1,0.5,1],[0.5,1,1,0.67],[1,0.67,1,0.18],[1,0.18,0.77,0],[0.77,0,0.23,0],[0.23,0,0,0.18],[0,0.18,0,0.33],[0,0.33,0.23,0.49],[0.23,0.49,1,0.49],[1,0.49,1,0.51]]]],"Y":[[0.52,[[0,0,0.52,0.5],[0.52,0.5,0.52,0.98],[0.52,0.98,0.52,1],[0.52,0.5,1,0],[1,0,1,0.02]]],[0.52,[[0,0,0.52,0.48],[0.52,0.48,0.52,0.98],[0.52,0.98,0.52,1],[0.52,0.48,1,0],[1,0,1,0.02]]]],"X":[[0.52,[[0,0.98,1,0],[1,0,1,0.02],[0,0,1,0.98],[1,0.98,1,1]]],[0.52,[[0,0.98,1,0],[1,0,1,0.02],[0,0,1,0.98],[1,0.98,1,1]]]],"φ":[[0.42,[[0.53,0.28,0.33,0.31],[0.33,0.31,0.2,0.36],[0.2,0.36,0.13,0.39],[0.13,0.39,0,0.53],[0,0.53,0,0.64],[0,0.64,0.07,0.72],[0.07,0.72,0.13,0.75],[0.13,0.75,0.27,0.78],[0.27,0.78,0.47,0.78],[0.47,0.78,0.67,0.75],[0.67,0.75,0.8,0.72],[0.8,0.72,0.87,0.67],[0.87,0.67,1,0.53],[1,0.53,1,0.42],[1,0.42,0.93,0.36],[0.93,0.36,0.87,0.31],[0.87,0.31,0.73,0.28],[0.73,0.28,0.53,0.28],[0.8,0,0.2,0.97],[0.2,0.97,0.2,1]]]]};
  var STROKE_TP = null;
  function strokeSamp(segs) {
    var p = [];
    segs.forEach(function (s) {
      var L = Math.hypot(s[2] - s[0], s[3] - s[1]), n = Math.max(1, Math.ceil(L / 0.04));
      for (var i = 0; i <= n; i++) p.push(s[0] + (s[2] - s[0]) * i / n, s[1] + (s[3] - s[1]) * i / n);
    });
    return p;
  }
  function strokeDist(A, B) { // A の 点から B への 近さの 平均 (点は [x, y, x, y …])
    var t = 0;
    for (var i = 0; i < A.length; i += 2) {
      var m = 1e9;
      for (var j = 0; j < B.length; j += 2) { var dx = A[i] - B[j], dy = A[i + 1] - B[j + 1], d = dx * dx + dy * dy; if (d < m) m = d; }
      t += Math.sqrt(m);
    }
    return t / (A.length / 2);
  }
  function strokeNorm(bb, seg) { // 字の 箱に 合わせる (細い 字 = 「1」は 縦の 大きさで)
    var w = bb[2] - bb[0], h = Math.max(bb[3] - bb[1], 1e-6), nar = w < 0.15 * h, c = (bb[0] + bb[2]) / 2;
    var X = function (x) { return nar ? 0.5 + (x - c) / h : (x - bb[0]) / w; }, Y = function (y) { return (y - bb[1]) / h; };
    var s = [];
    for (var i = 0; i < seg.length; i += 4) s.push([X(seg[i]), Y(seg[i + 1]), X(seg[i + 2]), Y(seg[i + 3])]);
    return { a: w / h, nar: nar, p: strokeSamp(s) };
  }
  function strokeChar(g, H) {
    var w = g.bb[2] - g.bb[0], h = g.bb[3] - g.bb[1];
    if (h < 0.3 * H && w < 0.3 * H) return '.';
    if (h < 0.35 * H) return '-';
    if (!STROKE_TP) {
      STROKE_TP = [];
      Object.keys(STROKE_FONT).forEach(function (k) { STROKE_FONT[k].forEach(function (t) { STROKE_TP.push({ k: k, a: t[0], nar: t[0] < 0.15, p: strokeSamp(t[1]) }); }); });
    }
    var n = strokeNorm(g.bb, g.seg), best = '?', bd = 0.09;
    STROKE_TP.forEach(function (t) {
      if (n.nar !== t.nar || (!n.nar && Math.abs(Math.log(n.a / t.a)) > 0.6)) return;
      var d = strokeDist(n.p, t.p);
      if (d >= bd) return;
      d = Math.max(d, strokeDist(t.p, n.p));
      if (d < bd) { bd = d; best = t.k; }
    });
    return best;
  }
  // 小さい 線の 図形 (8pt 未満の 線の 色ごと) → 触れる ものを 1 字に → 行 → 読む。戻り値 = pdf.js の 文字と 同じ 形 (str・transform・width)
  function strokeText(pdfjs, page, fnArray, argsArray) {
    var O = pdfjs.OPS, vp = page.getViewport({ scale: 1 });
    // 用紙が A3 より 大きい (A2 の S図 = 1726×1220pt) と 字も 大きい → 大きさの 決まりに 掛ける
    var Z = Math.max(1, Math.max(vp.width, vp.height) / 1191);
    var ctm = vp.transform.slice(), stack = [], col = '', path = null, figs = [];
    function P(x, y) { return [ctm[0] * x + ctm[2] * y + ctm[4], ctm[1] * x + ctm[3] * y + ctm[5]]; }
    for (var i = 0; i < fnArray.length; i++) {
      var fn = fnArray[i], a = argsArray[i];
      if (fn === O.save) stack.push([ctm.slice(), col]);
      else if (fn === O.restore) { var s0 = stack.pop(); if (s0) { ctm = s0[0]; col = s0[1]; } }
      else if (fn === O.transform) ctm = concat(ctm, a);
      else if (fn === O.paintFormXObjectBegin) { stack.push([ctm.slice(), col]); if (a && a[0]) ctm = concat(ctm, a[0]); }
      else if (fn === O.paintFormXObjectEnd) { var s1 = stack.pop(); if (s1) ctm = s1[0]; }
      else if (fn === O.setStrokeRGBColor) col = String(a[0]) + ',' + a[1] + ',' + a[2];
      else if (fn === O.setStrokeGray) col = 'g' + a[0];
      else if (fn === O.constructPath) {
        if (!path) path = { seg: [], cur: null };
        var ops = a[0], v = a[1], j = 0;
        for (var k = 0; k < ops.length; k++) {
          var op = ops[k];
          if (op === O.moveTo) { path.cur = P(v[j], v[j + 1]); j += 2; }
          else if (op === O.lineTo) { var p = P(v[j], v[j + 1]); j += 2; if (path.cur) path.seg.push(path.cur[0], path.cur[1], p[0], p[1]); path.cur = p; }
          else if (op === O.curveTo) j += 6;
          else if (op === O.curveTo2 || op === O.curveTo3 || op === O.rectangle) j += 4;
        }
      } else if (fn === O.stroke || fn === O.closeStroke) {
        if (path && path.seg.length) {
          var s = path.seg, bb = [Infinity, Infinity, -Infinity, -Infinity];
          for (var q = 0; q < s.length; q += 2) { bb[0] = Math.min(bb[0], s[q]); bb[2] = Math.max(bb[2], s[q]); bb[1] = Math.min(bb[1], s[q + 1]); bb[3] = Math.max(bb[3], s[q + 1]); }
          if (bb[2] - bb[0] < 8 * Z && bb[3] - bb[1] < 8 * Z) figs.push({ bb: bb, seg: s, c: col });
        }
        path = null;
      } else if (fn === O.endPath || (fn >= O.fill && fn <= O.closeEOFillStroke && fn !== O.stroke && fn !== O.closeStroke)) path = null;
    }
    // 触れる 図形 (同じ 色) = 1 字 (「X」= 線 2 本、「φ」= 丸 + 縦線)
    var n = figs.length, par = [], e = 0.2 * Z, G = 4 * Z, grid = {};
    for (var i2 = 0; i2 < n; i2++) par.push(i2);
    function root2(i) { while (par[i] !== i) i = par[i] = par[par[i]]; return i; }
    function near(f, g) {
      var A = f.seg, B = g.seg;
      for (var x = 0; x < A.length; x += 4) for (var y = 0; y < B.length; y += 4) {
        if (segX(A[x], A[x + 1], A[x + 2], A[x + 3], B[y], B[y + 1], B[y + 2], B[y + 3])) return true;
        if (Math.min(pd(A[x], A[x + 1], B, y), pd(A[x + 2], A[x + 3], B, y), pd(B[y], B[y + 1], A, x), pd(B[y + 2], B[y + 3], A, x)) < e) return true;
      }
      return false;
    }
    function pd(px, py, S, o) {
      var dx = S[o + 2] - S[o], dy = S[o + 3] - S[o + 1], L = dx * dx + dy * dy, t = L ? ((px - S[o]) * dx + (py - S[o + 1]) * dy) / L : 0;
      t = Math.max(0, Math.min(1, t));
      return Math.hypot(S[o] + t * dx - px, S[o + 1] + t * dy - py);
    }
    function segX(a, b, c, d, p, q, r, s) {
      function cr(x0, y0, x1, y1, x2, y2) { return (x1 - x0) * (y2 - y0) - (y1 - y0) * (x2 - x0); }
      return cr(a, b, c, d, p, q) * cr(a, b, c, d, r, s) < 0 && cr(p, q, r, s, a, b) * cr(p, q, r, s, c, d) < 0;
    }
    figs.forEach(function (f, k) {
      for (var gx = Math.floor(f.bb[0] / G); gx <= Math.floor(f.bb[2] / G); gx++) for (var gy = Math.floor(f.bb[1] / G); gy <= Math.floor(f.bb[3] / G); gy++) (grid[gx + ',' + gy] = grid[gx + ',' + gy] || []).push(k);
    });
    Object.keys(grid).forEach(function (key) {
      var l = grid[key];
      for (var x = 0; x < l.length; x++) for (var y = x + 1; y < l.length; y++) {
        var f = figs[l[x]], g = figs[l[y]];
        if (root2(l[x]) === root2(l[y]) || f.c !== g.c) continue;
        if (f.bb[0] > g.bb[2] + e || g.bb[0] > f.bb[2] + e || f.bb[1] > g.bb[3] + e || g.bb[1] > f.bb[3] + e) continue;
        if (near(f, g)) par[root2(l[x])] = root2(l[y]);
      }
    });
    var cl = {}, gs = [];
    figs.forEach(function (f, k) {
      var r = root2(k), c = cl[r];
      if (!c) { c = cl[r] = { bb: f.bb.slice(), seg: [], c: f.c }; gs.push(c); }
      c.bb = [Math.min(c.bb[0], f.bb[0]), Math.min(c.bb[1], f.bb[1]), Math.max(c.bb[2], f.bb[2]), Math.max(c.bb[3], f.bb[3])];
      for (var q = 0; q < f.seg.length; q++) c.seg.push(f.seg[q]);
    });
    gs = gs.filter(function (g) { return g.bb[2] - g.bb[0] < 8 * Z && g.bb[3] - g.bb[1] < 8 * Z; });
    return textFromGlyphs(pdfjs, vp, Z, gs, strokeChar);
  }
  // 字 (bb = 画面の 箱、c = 色) → 行 → chr で 読む → 通り芯・スリーブの 口径 だけ pdf.js の 文字と 同じ 形で 返す (線の 文字・画像の 文字 共通)
  function textFromGlyphs(pdfjs, vp, Z, gs, chr) {
    gs.sort(function (a, b) { return a.bb[0] - b.bb[0]; });
    // 行: 同じ 色・同じ 下の 線、前の 字の 終わりから 1.5 字 以内 (「スリーブ φ125」の 間 1.25 字)
    var lines = [];
    gs.forEach(function (g) {
      var h = g.bb[3] - g.bb[1], L = null;
      for (var k = 0; k < lines.length && !L; k++) {
        var l = lines[k], H = l.H;
        if (l.c !== g.c || g.bb[0] - l.x1 > 1.5 * H || g.bb[0] < l.x1 - 0.5 * H) continue;
        if (Math.abs(g.bb[3] - l.bot) < 0.35 * H || (h < 0.5 * H && g.bb[3] <= l.bot + 0.3 * H && g.bb[1] >= l.top - 0.3 * H)) L = l;
      }
      if (!L) { L = { c: g.c, g: [], x1: -Infinity, top: g.bb[1], bot: g.bb[3], H: Math.max(h, 0.5) }; lines.push(L); }
      L.g.push(g); L.x1 = Math.max(L.x1, g.bb[2]);
      if (h > 0.7 * L.H) { L.top = Math.min(L.top, g.bb[1]); L.bot = Math.max(L.bot, g.bb[3]); L.H = L.bot - L.top; }
    });
    var inv = pdfjs.Util.inverseTransform(vp.transform), out = [];
    function add(str, g0, g1, H, base) {
      var x0 = g0.bb[0], x1 = g1.bb[2];
      // 画面の 座標 [H, 0, 0, -H, x0, 基線] を PDF の 座標に 戻す (pdf.js の 文字と 同じ)
      out.push({ str: str, transform: pdfjs.Util.transform(inv, [H, 0, 0, -H, x0, base]), width: x1 - x0, height: H, stroke: true });
    }
    lines.forEach(function (l) {
      if (l.g.length < 2 || l.H < 2 * Z || l.H > 8 * Z) return;
      var ch = l.g.map(function (g) { return chr(g, l.H); }), s = ch.join('');
      // 通り芯: 「X5」「X5.5」が 近くて 1 行に なる → X・Y で 分ける
      if (/^([XY]\d+(\.\d)?)+$/.test(s)) {
        var st = 0;
        for (var k = 1; k <= ch.length; k++) if (k === ch.length || /[XY]/.test(ch[k])) { add(s.slice(st, k), l.g[st], l.g[k - 1], l.H, l.bot); st = k; }
        return;
      }
      // スリーブの 口径: 「φ」+ 2〜3 桁 (後ろに 数字が 続かない)
      var re = /φ(\d{2,3})(?!\d)/g, m;
      while ((m = re.exec(s))) add('スリーブ' + m[1] + 'φ', l.g[m.index], l.g[m.index + m[0].length - 1], l.H, l.bot);
      // 「幹線100φ(-260)」の 形 (数字 + φ、前に 数字が 無い)。漢字は 読まないので 前は「?」
      var re2 = /(^|[^\d])(\d{2,3})φ/g;
      while ((m = re2.exec(s))) { var st2 = m.index + m[1].length; add('スリーブ' + m[2] + 'φ', l.g[st2], l.g[st2 + m[2].length], l.H, l.bot); }
    });
    return out;
  }
  // ── 文字が 画像の PDF (ezPDF Maker、461526-2.pdf 2026-12-18): 図面の 字が 1 字ずつ 小さい 画像マスク (白黒の 絵)。
  //   画像の 中の 字の 部分 (インク) を 画面の 向きで 8×12 の 濃さに して 見本 (IMG_FONT) と 比べる。行に まとめる のは 線の 文字と 同じ
  var IMG_GW = 8, IMG_GH = 12;
  function imageGlyphs(pdfjs, page, fnArray, argsArray) {
    var O = pdfjs.OPS, vp = page.getViewport({ scale: 1 });
    var Z = Math.max(1, Math.max(vp.width, vp.height) / 1191);
    var ctm = vp.transform.slice(), stack = [], col = '', out = [], cache = {};
    function colOf(a) { return typeof a[0] === 'string' ? a[0] : [a[0], a[1], a[2]].join(','); }
    // 画像の 1 点が 字 (インク) か
    function reader(img) {
      var o = img;
      if (typeof img.data === 'string') { try { o = page.objs.has(img.data) ? page.objs.get(img.data) : null; } catch (e) { o = null; } }
      if (!o || !o.width || !o.height) return null;
      var w = o.width, h = o.height;
      if (o.data && o.data.length >= ((w + 7) >> 3) * h) {
        var d = o.data, bpr = (w + 7) >> 3;
        return { w: w, h: h, ink: function (x, y) { return !((d[y * bpr + (x >> 3)] >> (7 - (x & 7))) & 1); } };
      }
      if (o.bitmap && typeof document !== 'undefined') { // ブラウザ: ImageBitmap (透明で ない 所 = 字)
        var cv = document.createElement('canvas'); cv.width = w; cv.height = h;
        var g = cv.getContext('2d'); g.drawImage(o.bitmap, 0, 0);
        var px = g.getImageData(0, 0, w, h).data;
        return { w: w, h: h, ink: function (x, y) { return px[(y * w + x) * 4 + 3] > 127; } };
      }
      return null;
    }
    function one(img, m) {
      var key = typeof img.data === 'string' ? img.data : null, r = key && cache[key];
      if (!r) {
        var rd = reader(img);
        if (!rd) return;
        var x0 = Infinity, y0 = Infinity, x1 = -1, y1 = -1;
        for (var y = 0; y < rd.h; y++) for (var x = 0; x < rd.w; x++) if (rd.ink(x, y)) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
        if (x1 < 0) return;
        r = { rd: rd, ib: [x0, y0, x1 + 1, y1 + 1], grid: {} };
        if (key) cache[key] = r;
      }
      // インクの 箱を 画面へ (画像の 単位 正方形: 左上の 行 0 = v 1)
      var rd2 = r.rd, ib = r.ib, P = function (x, y) { var u = x / rd2.w, v = 1 - y / rd2.h; return [m[0] * u + m[2] * v + m[4], m[1] * u + m[3] * v + m[5]]; };
      var c = [P(ib[0], ib[1]), P(ib[2], ib[1]), P(ib[0], ib[3]), P(ib[2], ib[3])];
      var bb = [Math.min(c[0][0], c[1][0], c[2][0], c[3][0]), Math.min(c[0][1], c[1][1], c[2][1], c[3][1]), Math.max(c[0][0], c[1][0], c[2][0], c[3][0]), Math.max(c[0][1], c[1][1], c[2][1], c[3][1])];
      if (bb[2] - bb[0] > 8 * Z || bb[3] - bb[1] > 8 * Z || bb[3] - bb[1] < 0.3) return;
      // 画面の 向きの 8×12 の 濃さ (向き = 画像の 軸が 画面の どちらか。同じ 画像・同じ 向きは 1 回)
      var ok = [Math.sign(Math.round(m[0] * 100)), Math.sign(Math.round(m[1] * 100)), Math.sign(Math.round(m[2] * 100)), Math.sign(Math.round(m[3] * 100))].join(',');
      var gr = r.grid[ok];
      if (!gr) {
        var det = m[0] * m[3] - m[1] * m[2], gw = [], k3 = 3;
        for (var gy = 0; gy < IMG_GH; gy++) for (var gx = 0; gx < IMG_GW; gx++) {
          var hit = 0;
          for (var sy = 0; sy < k3; sy++) for (var sx = 0; sx < k3; sx++) {
            var X = bb[0] + (gx + (sx + 0.5) / k3) / IMG_GW * (bb[2] - bb[0]), Y = bb[1] + (gy + (sy + 0.5) / k3) / IMG_GH * (bb[3] - bb[1]);
            // 画面 → 画像の 単位 → 画素
            var dx = X - m[4], dy = Y - m[5], u = (m[3] * dx - m[2] * dy) / det, v = (-m[1] * dx + m[0] * dy) / det;
            var ix = Math.floor(u * rd2.w), iy = Math.floor((1 - v) * rd2.h);
            if (ix >= 0 && iy >= 0 && ix < rd2.w && iy < rd2.h && rd2.ink(ix, iy)) hit++;
          }
          gw.push(hit / (k3 * k3));
        }
        gr = r.grid[ok] = gw;
      }
      out.push({ bb: bb, c: col, g: gr, a: (bb[2] - bb[0]) / Math.max(0.01, bb[3] - bb[1]), id: key });
    }
    for (var i = 0; i < fnArray.length; i++) {
      var fn = fnArray[i], a = argsArray[i];
      if (fn === O.save) stack.push([ctm.slice(), col]);
      else if (fn === O.restore) { var s0 = stack.pop(); if (s0) { ctm = s0[0]; col = s0[1]; } }
      else if (fn === O.transform) ctm = concat(ctm, a);
      else if (fn === O.paintFormXObjectBegin) { stack.push([ctm.slice(), col]); if (a && a[0]) ctm = concat(ctm, a[0]); }
      else if (fn === O.paintFormXObjectEnd) { var s1 = stack.pop(); if (s1) ctm = s1[0]; }
      else if (fn === O.setFillRGBColor) col = colOf(a);
      else if (fn === O.setFillGray) col = 'g' + a[0];
      else if (fn === O.paintImageMaskXObject) one(a[0], ctm);
      else if (fn === O.paintImageMaskXObjectGroup) (a[0] || []).forEach(function (im) { one(im, im.transform ? concat(ctm, im.transform) : ctm); });
    }
    return out;
  }
  // 画像の 字の 見本 (461526-2.pdf: 通り芯の 丸の 字 = 灰・スリーブの 字 = ピンク)。[幅/高さ, 8×12 の 濃さ (0〜9、左上から 行ごと)]
  var IMG_FONT = {"0":[[0.94,"017997101883388149100194760000679600006996000069960000699600006976000067491001941883388101799710"],[0.48,"016996100850058036000063630000366300003680000008800000086300002663000036460000640840048001699610"]],"1":[[0.54,"000004990002699967999999333319990000099900000999000009990000099900000999000009990000099900000999"],[0.2,"000001693336699933333799000006990000069900000699000006990000069900000699000006990000069900000699"]],"2":[[0.98,"017998301883369559100078230000690000007700000493000049400006930001782000188100005953333399999999"],[0.43,"005998400861028549000036440000360000006600000382000038200005810000671000066000006700000099999999"]],"3":[[0.96,"038997103963388068000393000003930000068000099830000337930000007832000069870000774963379303899720"],[0.42,"015997400840039356000036210000360000017400066850000667810000005762000019740000393940027502799950"]],"4":[[1.02,"000019300000793000048930002939300086093004810930192009307733395399999999000009300000093000000930"],[0.48,"000039000000890000066900002809000083090005500900291009007300090099999999000009000000090000000900"]],"5":[[0.98,"199999933953333139200000390000005969983069433693220000870000006932000069770001963963389103899710"],[0.43,"399999963900000039000000360000003636762059633493450000460000003900000039740000462940049302799820"]],"6":[[0.95,"015998300894369249300086680000009626651098966981981001969600006977000069592000861884379201799730"],[0.44,"015898300661039238000044650000006313330085854781982000566400003865000039470000470761028401599830"]],"7":[[0.96,"999999993333337800000194000005910000095000004920000087000002940000079000001950000059100001970000"],[0.43,"999999990000005600000093000003700000084000002900000065000001910000057000000830000048000000740000"]],"8":[[0.96,"027997201983389159200295492002941881188101899810069669606910019696000069870000785963369503899830"]],"9":[[0.95,"038997102973488168000294960000779600006969100189189669890156626900000086680003932963498003899510"]],"X":[[1.34,"480000840850058004911940008447000029920000077000001991000056650002911920076006702920029275000057"]],"Y":[[1.34,"750000572910019207500570029119200074470000299200000770000006600000066000000660000006600000066000"]],"φ":[[0.51,"000026000000350000006200026697401811606481045009900630099007002763170182078878300063000000700000"]],"(":[[0.19,"000015930015740001851000295000007800000096000000960000007800000029500000018510000015740000001594"]],")":[[0.19,"564000000157400000016710000006710000019500000069000000690000019500000671000167100157400058400000"]]};
  var IMG_TP = null;
  function imgChar(g, H) {
    var w = g.bb[2] - g.bb[0], h = g.bb[3] - g.bb[1];
    if (h < 0.3 * H && w < 0.3 * H) return '.';
    if (h < 0.35 * H) return '-';
    if (!IMG_TP) {
      IMG_TP = [];
      Object.keys(IMG_FONT).forEach(function (k) { IMG_FONT[k].forEach(function (t) { IMG_TP.push({ k: k, a: t[0], g: t[1].split('').map(function (c) { return +c / 9; }) }); }); });
    }
    var best = '?', bd = 0.1;
    IMG_TP.forEach(function (t) {
      if (Math.abs(Math.log(Math.max(0.01, g.a) / t.a)) > 0.45) return;
      var d = 0;
      for (var i = 0; i < t.g.length; i++) d += Math.abs(g.g[i] - t.g[i]);
      d /= t.g.length;
      if (d < bd) { bd = d; best = t.k; }
    });
    return best;
  }
  function imageText(pdfjs, page, fnArray, argsArray) {
    var vp = page.getViewport({ scale: 1 }), Z = Math.max(1, Math.max(vp.width, vp.height) / 1191);
    return textFromGlyphs(pdfjs, vp, Z, imageGlyphs(pdfjs, page, fnArray, argsArray), imgChar);
  }
  // 文字が 少ない ページ (図面の 文字が 線) → 線の 文字を 読んで tc に 足す。それ以外は tc の まま
  function withStrokeText(pdfjs, page, tc, ol) {
    var n = 0, axis = false;
    tc.items.forEach(function (it) { var t = (it.str || '').replace(/\s+/g, ''); n += t.length; if (/^[XYＸＹ][\d０-９]/.test(t)) axis = true; });
    // 文字が 多くても 通り芯の 文字が 無い = 図面の 字が 画像 (461526-2.pdf: 注意書き だけ 文字)
    if (n >= 60 && axis) return Promise.resolve(tc);
    return (ol ? Promise.resolve(ol) : page.getOperatorList()).then(function (o) {
      var add = n < 60 ? strokeText(pdfjs, page, o.fnArray, o.argsArray) : [], how = 'line';
      var masks = 0;
      for (var i = 0; i < o.fnArray.length; i++) if (o.fnArray[i] === pdfjs.OPS.paintImageMaskXObject || o.fnArray[i] === pdfjs.OPS.paintImageMaskXObjectGroup) masks++;
      if (masks > 100) {
        var im = imageText(pdfjs, page, o.fnArray, o.argsArray);
        if (im.length > add.length) { add = im; how = 'image'; }
      }
      if (!add.length) return tc;
      var t = { items: tc.items.concat(add), styles: tc.styles, stroked: add.length, strokedHow: how };
      return t;
    });
  }

  function axisRect(info, name) {
    var m = info.marks.find(function (o) { return o.name === name; });
    if (!m) throw new Error('通り芯 ' + name + ' が 見つかりません');
    return m.r;
  }

  // 数える。range = [左, 右, 下, 上] の 通り芯の名前
  // 範囲 (通り芯の 文字の 中心。PDF pt)
  function boxOf(info, range, ext) {
    var xa = [cx(axisRect(info, range[0])), cx(axisRect(info, range[1]))].sort(function (a, b) { return a - b; });
    var ya = [cy(axisRect(info, range[2])), cy(axisRect(info, range[3]))].sort(function (a, b) { return a - b; });
    var b = [xa[0], ya[0], xa[1], ya[1]];
    // いちばん端の 通り芯の 辺は 外へ 1.6 スパン 広げる (端の 通り芯の 外に 出た 壁・部屋の アンカー。
    // 寸法線の 丸は もっと 外 = 約 2.8 スパン)。スパン = 通り芯 n → n+1 の 間隔 (910)
    var m = span(info) * (ext || 1.6);
    if (m) {
      var ex = function (n, names) { return names.length && (n === names[0] || n === names[names.length - 1]); };
      var xo = range.slice(0, 2).filter(function (n) { return ex(n, info.ax || []); }).map(function (n) { return cx(axisRect(info, n)); });
      var yo = range.slice(2, 4).filter(function (n) { return ex(n, info.ay || []); }).map(function (n) { return cy(axisRect(info, n)); });
      if (xo.indexOf(b[0]) >= 0) b[0] -= m;
      if (xo.indexOf(b[2]) >= 0) b[2] += m;
      if (yo.indexOf(b[1]) >= 0) b[1] -= m;
      if (yo.indexOf(b[3]) >= 0) b[3] += m;
    }
    return b;
  }
  // 通り芯 1 スパン (n → n+1、整数の 名前どうし) の 長さ (PDF pt) の 中央値。分からなければ 0
  function span(info) {
    var d = [];
    info.marks.forEach(function (o) {
      if (!/^[XY]\d+$/.test(o.name)) return;
      var nx = info.marks.find(function (p) { return p.name === o.name[0] + (parseInt(o.name.slice(1), 10) + 1); });
      if (nx) d.push(o.name[0] === 'X' ? Math.abs(cx(nx.r) - cx(o.r)) : Math.abs(cy(nx.r) - cy(o.r)));
    });
    if (!d.length) return 0;
    d.sort(function (a, b) { return a - b; });
    return d[d.length >> 1];
  }

  // (x, y) の 記号 (大きさ sz) を 囲む 小さい 四角 (4 辺) が あるか。⊠ (鋼製束) の 中の × を アンカーの × と 分ける
  function boxed(axis, x, y, sz) {
    if (!axis) return false;
    function has(x0, y0, x1, y1, a) { // この 辺 (縦か横) を 覆う 線
      for (var i = 0; i < axis.length; i += 4) {
        var p0 = axis[i], q0 = axis[i + 1], p1 = axis[i + 2], q1 = axis[i + 3], t = 0.15 * a;
        if (y0 === y1) {
          if (Math.abs(q0 - y0) < t && Math.abs(q1 - y0) < t && Math.min(p0, p1) < x0 + t && Math.max(p0, p1) > x1 - t) return true;
        } else if (Math.abs(p0 - x0) < t && Math.abs(p1 - x0) < t && Math.min(q0, q1) < y0 + t && Math.max(q0, q1) > y1 - t) return true;
      }
      return false;
    }
    for (var i = 0; i < axis.length; i += 4) {
      var t = axis[i + 1];
      if (Math.abs(axis[i + 3] - t) > 0.05 || t >= y) continue; // 上の 辺 の 候補 (横の線)
      var l = Math.min(axis[i], axis[i + 2]), r = Math.max(axis[i], axis[i + 2]), a = r - l;
      if (a < 0.9 * sz || a > 4 * sz) continue; // ⊠ が 1 つの束なら 四角 = 記号の 大きさ
      if (Math.abs((l + r) / 2 - x) > 0.25 * a || Math.abs(t + a / 2 - y) > 0.25 * a) continue;
      if (has(l, t + a, r, t + a, a) && has(l, t, l, t + a, a) && has(r, t, r, t + a, a)) return true;
    }
    return false;
  }

  // 線の少ない 束を 離れた 部分に 分ける (「××」のように 並べて 描いた 記号が 1 つの束に なる)。
  // 線が 多い 束 (円 = 短い線 数百本) は そのまま
  function split(u) {
    var n = u.seg.length / 4;
    if (n > 16) return splitBig(u);
    if (n < 4) return [u];
    var par = [];
    for (var i = 0; i < n; i++) par.push(i);
    function root(i) { while (par[i] !== i) i = par[i] = par[par[i]]; return i; }
    function bb(i) { var s = u.seg; return [Math.min(s[4 * i], s[4 * i + 2]), Math.min(s[4 * i + 1], s[4 * i + 3]), Math.max(s[4 * i], s[4 * i + 2]), Math.max(s[4 * i + 1], s[4 * i + 3])]; }
    var e = 0.15;
    for (var i = 0; i < n; i++) {
      var a = bb(i);
      for (var j = i + 1; j < n; j++) {
        var b = bb(j);
        if (a[0] <= b[2] + e && b[0] <= a[2] + e && a[1] <= b[3] + e && b[1] <= a[3] + e) par[root(i)] = root(j);
      }
    }
    var parts = {}, keys = [];
    for (var i = 0; i < n; i++) {
      var r = root(i), b = bb(i);
      if (!parts[r]) { parts[r] = { bb: b, seg: [] }; keys.push(r); }
      var p = parts[r];
      p.bb = [Math.min(p.bb[0], b[0]), Math.min(p.bb[1], b[1]), Math.max(p.bb[2], b[2]), Math.max(p.bb[3], b[3])];
      for (var k = 0; k < 4; k++) p.seg.push(u.seg[4 * i + k]);
    }
    if (keys.length < 2) return [u];
    return keys.map(function (k) { return parts[k]; }).filter(function (p) { return p.seg.length >= 8; }); // 線 2 本以上
  }

  // 線が 多い 束で 横長・縦長 (1.5 倍 以上) = 円が 2 つ 以上 続けて 描いてある (「●●」0.9pt 離れ、439097.pdf)。
  // 続く 線が 触れる 所で つなぎ、触れる 部分どうしを まとめる (● の 中の 輪 = 同じ 記号)
  function splitBig(u) {
    var w = u.bb[2] - u.bb[0], h = u.bb[3] - u.bb[1];
    // 横長・縦長で ない 束も 離れた 同じ 大きさの 記号 (L 字に 並んだ ●●● = 角の 3 つ、460616.pdf p3 X0・Y16) なら 分ける
    var square = Math.max(w, h) < 1.5 * Math.min(w, h);
    var s = u.seg, n = s.length / 4, e = 0.15, parts = [], cur = null;
    function sb(i) { return [Math.min(s[4 * i], s[4 * i + 2]), Math.min(s[4 * i + 1], s[4 * i + 3]), Math.max(s[4 * i], s[4 * i + 2]), Math.max(s[4 * i + 1], s[4 * i + 3])]; }
    function touch(a, b) { return a[0] <= b[2] + e && b[0] <= a[2] + e && a[1] <= b[3] + e && b[1] <= a[3] + e; }
    // 同じ 記号 = 小さい方の 半分 以上 重なる (● の 中の 輪)。●● が 0.5pt 重なって 描いてあっても 別 (441260-3.pdf)
    function same(a, b) {
      var w = Math.min(a[2], b[2]) - Math.max(a[0], b[0]) + e, h = Math.min(a[3], b[3]) - Math.max(a[1], b[1]) + e;
      if (w <= 0 || h <= 0) return false;
      var sa = Math.max(a[2] - a[0], 0.1) * Math.max(a[3] - a[1], 0.1), sb = Math.max(b[2] - b[0], 0.1) * Math.max(b[3] - b[1], 0.1);
      return w * h >= 0.5 * Math.min(sa, sb);
    }
    for (var i = 0; i < n; i++) {
      var b = sb(i);
      if (!cur || !touch(cur.last, b)) { cur = { bb: b.slice(), idx: [] }; parts.push(cur); }
      cur.idx.push(i); cur.last = b;
      cur.bb = [Math.min(cur.bb[0], b[0]), Math.min(cur.bb[1], b[1]), Math.max(cur.bb[2], b[2]), Math.max(cur.bb[3], b[3])];
    }
    function merge(ps, f) {
      ps = ps.map(function (p) { return { bb: p.bb.slice(), idx: p.idx.slice() }; });
      for (var moved = true; moved;) {
        moved = false;
        for (var a = 0; a < ps.length && !moved; a++) for (var c = a + 1; c < ps.length; c++) {
          if (!f(ps[a].bb, ps[c].bb)) continue;
          var p = ps[a], q = ps[c];
          p.bb = [Math.min(p.bb[0], q.bb[0]), Math.min(p.bb[1], q.bb[1]), Math.max(p.bb[2], q.bb[2]), Math.max(p.bb[3], q.bb[3])];
          p.idx = p.idx.concat(q.idx); ps.splice(c, 1); moved = true; break;
        }
      }
      return ps;
    }
    var out = merge(parts, touch); // 離れた 記号 (●● 0.9pt 離れ、439097.pdf)
    if (square) {
      var sz = out.map(function (p) { return Math.max(p.bb[2] - p.bb[0], p.bb[3] - p.bb[1]); });
      var big = Math.max.apply(null, sz), small = Math.min.apply(null, sz);
      if (out.length < 2 || small < 0.67 * big || big > 0.7 * Math.max(w, h)) return [u];
    } else if (out.length < 2) {
      // 少し 重なった 大きい 記号 2 つ (●● 0.5pt 重なり、441260-3.pdf)。小さい 丸の 並び (寸法線の ○○○) は 分けない
      var two = merge(parts, same), L = Math.max(w, h);
      out = two.length === 2 && two.every(function (p) { return Math.max(p.bb[2] - p.bb[0], p.bb[3] - p.bb[1]) >= 0.45 * L; }) ? two : [];
    }
    if (out.length < 2) return [u];
    return out.map(function (p) {
      p.idx.sort(function (x, y) { return x - y; });
      var seg = [];
      p.idx.forEach(function (i) { for (var k = 0; k < 4; k++) seg.push(s[4 * i + k]); });
      return { bb: p.bb, seg: seg };
    }).filter(function (p) { return p.seg.length >= 8; });
  }

  // インサートナット の 形 (凡例の ▼、線 27 本。大きさ 1 に した 座標 x0, y0, x1, y1 …)。1.pdf・x-sq.pdf の 凡例。
  // 凡例に インサートナット が 無い 図面でも これで 探す (2026-11-09 利用者の要望)。点数は 良い方
  var NUT = 'インサートナット';
  var NUT_SEGS = [
    [0.491,0.877,0.561,0.807,0.474,0.842,0.632,0.684,0.439,0.807,0.702,0.561,0.421,0.772,0.772,0.421,0.404,0.737,0.842,0.298,0.386,0.702,0.912,0.175,0.368,0.649,0.982,0.035,0.333,0.614,0.965,0,0.316,0.579,0.895,0,0.298,0.544,0.842,0,0.281,0.509,0.789,0,0.263,0.474,0.719,0,0.246,0.439,0.667,0,0.211,0.386,0.614,0,0.193,0.351,0.544,0,0.175,0.316,0.491,0,0.158,0.281,0.439,0,0.14,0.246,0.368,0,0.105,0.211,0.316,0,0.088,0.158,0.263,0,0.07,0.123,0.193,0,0.053,0.088,0.14,0,0.035,0.053,0.088,0,0.018,0.018,0.018,0,0,0,0.509,0.912,0,0,1,0,1,0,0.509,0.912],
    [0.489,0.894,0.553,0.83,0.468,0.851,0.617,0.681,0.447,0.809,0.702,0.553,0.426,0.787,0.766,0.426,0.404,0.745,0.83,0.298,0.383,0.702,0.915,0.17,0.362,0.66,0.979,0.043,0.34,0.617,0.957,0,0.319,0.596,0.894,0,0.298,0.553,0.83,0,0.277,0.511,0.787,0,0.255,0.468,0.723,0,0.234,0.426,0.66,0,0.213,0.383,0.596,0,0.191,0.362,0.553,0,0.17,0.319,0.489,0,0.149,0.277,0.426,0,0.128,0.234,0.362,0,0.106,0.191,0.298,0,0.085,0.17,0.255,0,0.064,0.128,0.191,0,0.043,0.085,0.128,0,0.021,0.043,0.064,0,0,0,0,0,0,0,0.489,0.915,0,0,1,0,1,0,0.489,0.915], // x-sq.pdf の 凡例 (少し 違う 形)
  ];

  // samples = 学習の 見本 [{ neg, seg, leg, size }] (無ければ 今までと 同じ)
  // legRuns = 凡例の 記号を 探す 束 (JWW を PDF の 凡例で 数える時は PDF の 束。省略 = runs)
  // 線 2 本の V (頂点で つながる) → 残りの 辺を 足して 三角に (457911.pdf の ▽ は 1 辺が 閉じる線・別の 線)
  function closeV(u) {
    var q = u.seg;
    if (q.length !== 8) return u;
    var e = 0.05 * size(u) + 0.05, P = [[q[0], q[1]], [q[2], q[3]]], R = [[q[4], q[5]], [q[6], q[7]]];
    for (var i = 0; i < 2; i++) for (var j = 0; j < 2; j++) {
      if (Math.abs(P[i][0] - R[j][0]) < e && Math.abs(P[i][1] - R[j][1]) < e) {
        var a = P[1 - i], b = R[1 - j]; // 三角の 残りの 1 辺 (閉じる線で 描いて あった)
        return { bb: u.bb, seg: q.concat([a[0], a[1], b[0], b[1]]) };
      }
    }
    return u;
  }

  // 接する 小さい 束を 合わせる (合わせて lim pt まで)。◇ を 左右の 三角 2 つで 別々に 描いた 図面 (457911.pdf)
  function mergeTouching(ps, lim) {
    var G = 8, grid = {}, out = ps.map(function (p) { return { bb: p.bb.slice(), seg: p.seg.slice(), dead: false }; });
    function key(x, y) { return Math.floor(x / G) + ',' + Math.floor(y / G); }
    out.forEach(function (p, i) { var k = key((p.bb[0] + p.bb[2]) / 2, (p.bb[1] + p.bb[3]) / 2); (grid[k] = grid[k] || []).push(i); });
    var changed = true;
    while (changed) {
      changed = false;
      for (var i = 0; i < out.length; i++) {
        var p = out[i];
        if (p.dead) continue;
        var cx0 = Math.floor((p.bb[0] + p.bb[2]) / 2 / G), cy0 = Math.floor((p.bb[1] + p.bb[3]) / 2 / G);
        for (var dx = -2; dx <= 2; dx++) for (var dy = -2; dy <= 2; dy++) {
          (grid[(cx0 + dx) + ',' + (cy0 + dy)] || []).forEach(function (j) {
            var o = out[j];
            if (j === i || o.dead || p.dead) return;
            var t0 = 0.3;
            var inside = (o.bb[0] >= p.bb[0] - t0 && o.bb[2] <= p.bb[2] + t0 && o.bb[1] >= p.bb[1] - t0 && o.bb[3] <= p.bb[3] + t0) ||
              (p.bb[0] >= o.bb[0] - t0 && p.bb[2] <= o.bb[2] + t0 && p.bb[1] >= o.bb[1] - t0 && p.bb[3] <= o.bb[3] + t0);
            // 小さい 欠片 どうし (◇ の 半分) か、片方が もう片方の 中 (◈ の 塗りと 枠)。▽ と 隣の 四角は 合わせない
            if (!inside && (size(p) > 0.7 * lim || size(o) > 0.7 * lim)) return;
            // 記号の 中の ごく 小さい 別の 印 (461388-2.pdf p2 X10・Y4 の ◇ の 中に 基礎の □ 2.8pt・斜線の ▶ 4pt) は 合わせない
            //   (合わせると ◇ が 40φ の 形に。◈ の 塗り・⟠ の 十字は 記号の 半分 以上)
            if (inside && Math.min(size(p), size(o)) < 0.3 * Math.max(size(p), size(o))) return;
            var t = 0.3;
            if (o.bb[0] > p.bb[2] + t || o.bb[2] < p.bb[0] - t || o.bb[1] > p.bb[3] + t || o.bb[3] < p.bb[1] - t) return;
            var u = [Math.min(p.bb[0], o.bb[0]), Math.min(p.bb[1], o.bb[1]), Math.max(p.bb[2], o.bb[2]), Math.max(p.bb[3], o.bb[3])];
            if (u[2] - u[0] > lim || u[3] - u[1] > lim) return;
            // 片方が もう片方の 中に ある (◈ の 塗りと 枠) か、辺で 接する (◇ の 半分) 時だけ
            // 中に ある (塗りと 枠) は 同じ 線を 1 回に。辺で 接する (◇ の 半分) は 間の 線を 消す
            // (460225.pdf p6 の ◆◆: 枠と 塗りの 束を dropShared で 合わせると 線が 48+9 → 15 本に なっていた)
            // 中の 束は 覚えておく: 合わせた 束が 何にも 合わない 時は 中の 束 だけで もう一度 (461521-2.pdf X7・X18 Y8 の ▽ 100φ:
            //   同じ ▽ を 単独 と「スリーブ配置不可」の 斜線と 同じ パス の 2 回 描いてあり、単独の ▽ が 斜線の 束に 吸われて 合わなかった)
            if (inside) {
              (p.alt = p.alt || []).push({ bb: o.bb.slice(), seg: o.seg.slice() });
              var q = o.seg; for (var k = 0; k < q.length; k += 4) if (!hasSeg(p.seg, q[k], q[k + 1], q[k + 2], q[k + 3])) p.seg.push(q[k], q[k + 1], q[k + 2], q[k + 3]);
            }
            else p.seg = dropShared(p.seg.concat(o.seg));
            p.bb = u; o.dead = true; changed = true;
          });
        }
      }
    }
    return out.filter(function (p) { return !p.dead; }).map(function (p) { return p.alt ? { bb: p.bb, seg: p.seg, alt: p.alt } : { bb: p.bb, seg: p.seg }; });
  }

  // 2 回 描いた 同じ 線 (◇ の 左右の 三角の 間の 線) を 消す
  function dropShared(q) {
    var n = q.length / 4, kill = new Uint8Array(n), e = 0.05;
    for (var i = 0; i < n; i++) for (var j = i + 1; j < n; j++) {
      if (kill[i] || kill[j]) continue;
      var a = 4 * i, b = 4 * j;
      var same = (Math.abs(q[a] - q[b]) < e && Math.abs(q[a + 1] - q[b + 1]) < e && Math.abs(q[a + 2] - q[b + 2]) < e && Math.abs(q[a + 3] - q[b + 3]) < e) ||
        (Math.abs(q[a] - q[b + 2]) < e && Math.abs(q[a + 1] - q[b + 3]) < e && Math.abs(q[a + 2] - q[b]) < e && Math.abs(q[a + 3] - q[b + 1]) < e);
      if (same) { kill[i] = kill[j] = 1; }
    }
    var out = [];
    for (var k = 0; k < n; k++) if (!kill[k]) out.push(q[4 * k], q[4 * k + 1], q[4 * k + 2], q[4 * k + 3]);
    return out.length >= 8 ? out : q;
  }

  // 束を 90° × t 回す (外形の 中心で)
  function turn(u, t) {
    var cx0 = (u.bb[0] + u.bb[2]) / 2, cy0 = (u.bb[1] + u.bb[3]) / 2, seg = u.seg.slice();
    for (var n = 0; n < t; n++) for (var i = 0; i < seg.length; i += 2) {
      var x = seg[i] - cx0, y = seg[i + 1] - cy0;
      seg[i] = cx0 - y; seg[i + 1] = cy0 + x;
    }
    var bb = [Infinity, Infinity, -Infinity, -Infinity];
    for (var j = 0; j < seg.length; j += 2) {
      bb[0] = Math.min(bb[0], seg[j]); bb[1] = Math.min(bb[1], seg[j + 1]); bb[2] = Math.max(bb[2], seg[j]); bb[3] = Math.max(bb[3], seg[j + 1]);
    }
    return { bb: bb, seg: seg };
  }

  // opts (スリーブ): legend = 凡例 (info.legend の 代わり)、rot = どの 種類も 4 向き、noNut = インサートナットを 足さない、
  //   maxRatio = 平面の 記号は 凡例の 何倍まで (アンカー 1.2。スリーブは 平面の方が 大きい = 1.8 倍)
  /**
   * 크기 조절 (2026-11-19 사용자 요청): 종류 → 단계 (−10 … +10). 0 = 자동 (그 종류의 가장 많은 크기 ±20%).
   * 단계마다 기준 크기를 범례 기호 크기의 10% 씩 (+1 = 자동 + 범례 × 0.1). 범례의 ● 와 같은 모양의 작은 검은 점이 더 많아
   * 기준이 그쪽으로 잡힐 때 고침 (459819.pdf: 자동 1.5pt = 작은 점, 실제 기호 ≈ 3pt)
   */
  var sizeAdj = {};
  root.aiwaAnchorSetSizeAdj = function (json) {
    try { sizeAdj = JSON.parse(json || '{}') || {}; } catch (e) { sizeAdj = {}; }
  };
  function adjOf(k) { var v = Number(sizeAdj[k]) || 0; return Math.max(-9, Math.min(10, Math.round(v))); }

  function countOn(info, runs, range, samples, legRuns, opts) {
    opts = opts || {};
    var LR = legRuns || runs;
    var maxRatio = opts.maxRatio || 1.2;
    var TH = opts.th || TH0;
    if (opts.legend) info = Object.assign({}, info, { legend: opts.legend });
    var leg = info.legend;
    if (!leg || !leg.length) throw new Error('凡例 (アンカーボルト) が 見つかりません');
    var box = boxOf(info, range);
    var X0 = box[0], Y0 = box[1], X1 = box[2], Y1 = box[3];

    var L = {}, Lsize = {}, Lbox = {}, Lseg = {}, kinds = [];
    var legBB = []; // 凡例の 記号 自体 (範囲を 広げると 凡例が 入る 図面、441560.pdf の ⊕) は 数えない
    leg.forEach(function (e) {
      var r = e.r, h = r.y1 - r.y0;
      var cand = LR.filter(function (u) {
        return u.bb[2] <= r.x0 + 0.5 && u.bb[0] >= r.x0 - 3 * h && Math.abs((u.bb[1] + u.bb[3]) / 2 - cy(r)) < h;
      });
      if (!cand.length) { e.missing = true; return; }
      cand.forEach(function (c) { legBB.push(c.bb); });
      var u = { bb: [Math.min.apply(null, cand.map(function (c) { return c.bb[0]; })), Math.min.apply(null, cand.map(function (c) { return c.bb[1]; })),
        Math.max.apply(null, cand.map(function (c) { return c.bb[2]; })), Math.max.apply(null, cand.map(function (c) { return c.bb[3]; }))],
        seg: [] };
      cand.forEach(function (c) { for (var i = 0; i < c.seg.length; i++) u.seg.push(c.seg[i]); });
      var s = sig(u);
      L[e.kind] = opts.rot ? [s, sig(turn(u, 1)), sig(turn(u, 2)), sig(turn(u, 3))] // 線を 回す (細い ▽ は 32px で 回すと 1px ずれる)
        : e.kind === 'インサートナット' ? [s, rotSig(s, 1), rotSig(s, 2), rotSig(s, 3)] : [s];
      Lseg[e.kind] = norm(u);
      Lsize[e.kind] = size(u);
      Lbox[e.kind] = boxed(LR.axis, (u.bb[0] + u.bb[2]) / 2, (u.bb[1] + u.bb[3]) / 2, size(u)); // 凡例 自体が 四角 付き
      kinds.push(e.kind);
    });
    // 凡例に インサートナット が 無い (記号が 読めない) → 決まった 形で 探す
    var leg2 = leg.slice(), auto = {};
    if (opts.noNut) {
      // スリーブ: インサートナット は 無い
    } else if (kinds.indexOf(NUT) < 0) {
      L[NUT] = [];
      NUT_SEGS.forEach(function (t) {
        var ns = sig(unit(t));
        L[NUT].push(ns, rotSig(ns, 1), rotSig(ns, 2), rotSig(ns, 3));
      });
      Lbox[NUT] = false;
      Lseg[NUT] = NUT_SEGS[0];
      auto[NUT] = true;
      kinds.push(NUT);
      var ne = leg2.find(function (e) { return e.kind === NUT; });
      if (ne) { ne = leg2[leg2.indexOf(ne)] = Object.assign({}, ne, { missing: false, auto: true }); }
      else leg2.push({ kind: NUT, label: 'インサートナット（凡例に なし・形で 探す）', auto: true });
    } else {
      // 凡例に ある 時も 決まった ▼ の 形と 比べ、良い方 (凡例と 少し 違う 線 12 本の ▲ が 0.848、441560.pdf)
      NUT_SEGS.forEach(function (t) {
        var ns = sig(unit(t));
        L[NUT].push(ns, rotSig(ns, 1), rotSig(ns, 2), rotSig(ns, 3));
      });
    }

    // 学習の 見本: 見本の 凡例の形に いちばん 合う 今の 凡例の 種類へ (点数 ≥ TH)。neg = アンカーではない
    var S = {}, NEG = [], nSample = 0;
    (samples || []).forEach(function (x) {
      if (!x || !x.seg || x.seg.length < 8) return;
      var s = sig(unit(x.seg));
      if (x.neg) { NEG.push(s); return; }
      if (!x.leg || x.leg.length < 8) return;
      // 線 1 本 だけの 見本 (破線の 欠片を 押して 登録、461388-2.pdf の 125φ 10.92) は 使わない → 凡例の 「－」・寸法線が 125φ に
      if (flat(unit(x.seg))) return;
      var ls = sig(unit(x.leg)), bk = null;
      kinds.forEach(function (k) {
        L[k].forEach(function (l) { var sc = score(ls, l); if (!bk || sc > bk[1]) bk = [k, sc]; });
      });
      // 大きさは 見本の 図面の 凡例との 比 × この 図面の 凡例 (縮尺の 違う 図面。439097.pdf の DM16 1.6pt が
      // 他の 図面の 寸法線の 丸 1.7pt と 合っていた)。lsize の 無い 古い 見本は 見本の 大きさ
      var sz = x.size || 0;
      if (sz && x.lsize > 0 && Lsize[bk && bk[0]] > 0) sz = sz / x.lsize * Lsize[bk[0]];
      // 見本の 形が この 図面の 他の 種類の 凡例に もっと 合う (● を DM16 ○ として 覚えた 459819.pdf) → 凡例と 矛盾するので 使わない
      if (bk && bk[1] >= TH) {
        var own = 0, other = 0;
        kinds.forEach(function (k) {
          L[k].forEach(function (l) { var sc = score(s, l); if (k === bk[0]) own = Math.max(own, sc); else other = Math.max(other, sc); });
        });
        if (other >= TH && other > own) return;
        (S[bk[0]] = S[bk[0]] || []).push({ s: s, size: sz }); nSample++;
      }
    });

    var found = [], excluded = [];
    var pieces = [];
    runs.forEach(function (u) { split(u).forEach(function (p) { pieces.push(opts.closeV ? closeV(p) : p); }); });
    if (opts.merge) pieces = mergeTouching(pieces, opts.merge);
    var near = []; // 範囲の中の 束 (画面で 直す時に 使う)
    // 平面図の 記号は 凡例より 小さい (13 枚で 凡例の 0.35〜0.86 倍)。1.2 倍より 大きい ものは その 種類 ではない
    // (鋼製束 NLK-23N の 斜線の 四角 3.36pt が 凡例 ▪ M8 1.44pt と 0.95、441560.pdf)
    function bestOf(s, sz) {
      var best = null;
      kinds.forEach(function (k) {
        // 크기를 키워 조절했으면 그만큼 큰 것도 후보로
        if (!auto[k] && sz > maxRatio * Lsize[k] + Math.max(0, 0.1 * adjOf(k) * Lsize[k])) return;
        L[k].forEach(function (l) {
          var sc = score(s, l, opts.cov);
          if (!best || sc > best[1]) best = [k, sc, 0];
        });
        (S[k] || []).forEach(function (l) {
          // 見本は 大きさも 覚えている → 大きさが 大きく 違う 束には 使わない (459819.pdf: 3.3pt の ● 見本が 壁の 1.4pt の 点に 合って 220 個)
          if (l.size > 0 && (sz < 0.6 * l.size || sz > 1.67 * l.size)) return;
          var sc = score(s, l.s, opts.cov);
          if (!best || sc > best[1]) best = [k, sc, l.size || -1];
        });
      });
      return best;
    }
    function take(u, s, best) {
      var x = (u.bb[0] + u.bb[2]) / 2, y = (u.bb[1] + u.bb[3]) / 2;
      var nb = -1;
      NEG.forEach(function (l) { nb = Math.max(nb, score(s, l)); });
      if (nb >= TH && nb > best[1]) { excluded.push([best[0], Math.round(x * 100) / 100, Math.round(y * 100) / 100]); return; }
      found.push({ x: x, y: y, kind: best[0], score: best[1], size: size(u), sample: best[2], bb: u.bb });
    }
    function part(seg) {
      var bb = [Infinity, Infinity, -Infinity, -Infinity];
      for (var i = 0; i < seg.length; i += 2) {
        bb[0] = Math.min(bb[0], seg[i]); bb[1] = Math.min(bb[1], seg[i + 1]);
        bb[2] = Math.max(bb[2], seg[i]); bb[3] = Math.max(bb[3], seg[i + 1]);
      }
      return { bb: bb, seg: seg };
    }
    // 記号に 重ねて 描いた ⊠ (鋼製束。四角 4 辺 + 対角線 2 本) が 同じ 束 (461029-anchor.pdf X9.5・Y9.5 の ◀) → ⊠ の 6 本を 外す
    function dropSqX(u) {
      var seg = u.seg, n = seg.length / 4, E = 0.05;
      function at(x0, y0, x1, y1) { // この 線 (向きは どちらでも) の 番号
        for (var k = 0; k < n; k++) {
          var a = seg[4 * k], b = seg[4 * k + 1], c = seg[4 * k + 2], d = seg[4 * k + 3];
          if ((Math.abs(a - x0) < E && Math.abs(b - y0) < E && Math.abs(c - x1) < E && Math.abs(d - y1) < E) ||
            (Math.abs(a - x1) < E && Math.abs(b - y1) < E && Math.abs(c - x0) < E && Math.abs(d - y0) < E)) return k;
        }
        return -1;
      }
      for (var i = 0; i < n; i++) {
        var y = seg[4 * i + 1];
        if (Math.abs(seg[4 * i + 3] - y) > E) continue;
        var l = Math.min(seg[4 * i], seg[4 * i + 2]), r = Math.max(seg[4 * i], seg[4 * i + 2]), a = r - l;
        if (a < 1) continue;
        for (var sg = -1; sg <= 1; sg += 2) {
          var y2 = y + sg * a, t = Math.min(y, y2), b = Math.max(y, y2);
          var ks = [at(l, y2, r, y2), at(l, t, l, b), at(r, t, r, b), at(l, t, r, b), at(l, b, r, t)];
          if (ks.some(function (k) { return k < 0; })) continue;
          ks.push(i);
          var rest = [];
          for (var k = 0; k < n; k++) if (ks.indexOf(k) < 0) rest.push(seg[4 * k], seg[4 * k + 1], seg[4 * k + 2], seg[4 * k + 3]);
          return rest.length >= 32 ? part(rest) : null;
        }
      }
      return null;
    }
    // 記号の 下に 文字の 下線・引出線 (縦か 横の まっすぐな 線) が 一緒に なった 束 (459819.pdf p7 Y0.5 X3.5〜X6:
    // △ 6.5pt の 底辺の 左へ 14.5pt の 横線 → 幅 15pt、◈ も 合わない) → 残りの 外形から 長さの 30% 以上 はみ出す 線を 外す
    function stripTails(u) {
      var seg = u.seg, n = seg.length / 4, keep = [];
      for (var i = 0; i < n; i++) keep.push(i);
      for (var pass = 0; pass < 3; pass++) {
        var rest = part([].concat.apply([], keep.map(function (i) { return seg.slice(i * 4, i * 4 + 4); })));
        var w = rest.bb[2] - rest.bb[0], h = rest.bb[3] - rest.bb[1];
        var drop = keep.filter(function (i) {
          var x0 = seg[i * 4], y0 = seg[i * 4 + 1], x1 = seg[i * 4 + 2], y1 = seg[i * 4 + 3];
          var hz = Math.abs(y0 - y1) < 0.05, vt = Math.abs(x0 - x1) < 0.05;
          if (!hz && !vt) return false;
          var a0 = hz ? Math.min(x0, x1) : Math.min(y0, y1), a1 = hz ? Math.max(x0, x1) : Math.max(y0, y1), len = a1 - a0;
          // 他の 線だけの 外形 (この 線と 同じ 位置の 重ね書きも 除く)
          var o = keep.filter(function (j) {
            if (j === i) return false;
            var p0 = seg[j * 4], q0 = seg[j * 4 + 1], p1 = seg[j * 4 + 2], q1 = seg[j * 4 + 3];
            return !(Math.abs(Math.min(p0, p1) - Math.min(x0, x1)) < 0.05 && Math.abs(Math.max(p0, p1) - Math.max(x0, x1)) < 0.05 &&
              Math.abs(Math.min(q0, q1) - Math.min(y0, y1)) < 0.05 && Math.abs(Math.max(q0, q1) - Math.max(y0, y1)) < 0.05);
          });
          if (o.length < 3) return false;
          var ob = part([].concat.apply([], o.map(function (j) { return seg.slice(j * 4, j * 4 + 4); }))).bb;
          var b0 = hz ? ob[0] : ob[1], b1 = hz ? ob[2] : ob[3];
          var out = Math.max(0, b0 - a0) + Math.max(0, a1 - b1);
          // 長い 線が はみ出す、または 短い 線が ほとんど 外 (切れた 下線の かけら、◈ 給湯器 の 左 2.9pt)
          return (len >= 0.45 * Math.max(ob[2] - ob[0], ob[3] - ob[1]) && out >= 0.3 * len && len > 1.2 * (b1 - b0)) || (len >= 1 && out >= 0.8 * len);
        });
        if (!drop.length) break;
        keep = keep.filter(function (i) { return drop.indexOf(i) < 0; });
        if (w <= 0 && h <= 0) break;
      }
      if (keep.length === n || keep.length < 3) return null;
      return part([].concat.apply([], keep.map(function (i) { return seg.slice(i * 4, i * 4 + 4); })));
    }
    pieces.forEach(function (u) {
      var x = (u.bb[0] + u.bb[2]) / 2, y = (u.bb[1] + u.bb[3]) / 2;
      if (size(u) < 0.8 || !(X0 - 6 <= x && x <= X1 + 6 && Y0 - 6 <= y && y <= Y1 + 6)) return;
      if (legBB.some(function (b) { return x >= b[0] - 0.5 && x <= b[2] + 0.5 && y >= b[1] - 0.5 && y <= b[3] + 0.5; })) return;
      var s = sig(u), best = bestOf(s, size(u));
      if (opts.dbg) opts.dbg(u, best);
      if ((!best || best[1] < TH) && opts.rot) {
        var t = stripTails(u);
        var st = t && sig(t), bt = t && bestOf(st, size(t));
        if (bt && bt[1] >= TH) { near.push(t); take(t, st, bt); return; }
      }
      // ▼ は 0.01 甘く (CAD の 丸めで 角が 0.12pt 短い ▲ が 0.8485、461029-anchor.pdf X8〜X8.5・Y4)
      if (best && best[0] === NUT && best[1] < TH && best[1] >= TH - 0.01) best = [best[0], TH, best[2]];
      if (!best || best[1] < TH) {
        var v = dropSqX(u), sv = v && sig(v), bv = v && bestOf(sv, size(v));
        if (bv && bv[1] >= TH) { near.push(v); take(v, sv, bv); return; }
        // 重ねて 描いた 同じ 記号 2 つ (◀▲ が 重なって 線 24 本の 1 つの束、441195.pdf) → 描いた 順の 半分ずつ。両方 合えば 2 つ
        var n = u.seg.length / 4;
        if (n >= 16 && n <= 64 && n % 2 === 0) {
          var a = part(u.seg.slice(0, n * 2)), b = part(u.seg.slice(n * 2));
          var sa = sig(a), sb = sig(b), ba = bestOf(sa, size(a)), bb = bestOf(sb, size(b));
          if (ba && bb && ba[1] >= TH && bb[1] >= TH) { near.push(a, b); take(a, sa, ba); take(b, sb, bb); near.push(u); return; }
        }
        // 合わせる 前の 中の 束 (mergeTouching の alt) が 1 つ だけ 合えば それ
        var al = (u.alt || []).map(function (a) { var sa = sig(a); return { u: a, s: sa, b: bestOf(sa, size(a)) }; })
          .filter(function (o) { return o.b && o.b[1] >= TH && (!opts.altOk || opts.altOk(o.b[0])); });
        if (al.length === 1) { near.push(al[0].u); take(al[0].u, al[0].s, al[0].b); return; }
        near.push(u);
        return;
      }
      near.push(u);
      take(u, s, best);
    });

    // 小さい 四角の中の 記号 (⊠ = 鋼製束 など) は アンカーではない → 別に 数える (合計に 入れない)。
    // 大きさの 最頻値より 前に 分ける (⊠ が 多いと 本当の × が 大きさで 落ちる)
    var BOX = '四角の中の記号', boxes = [];
    found = found.filter(function (f) {
      if (Lbox[f.kind] || !boxed(runs.axis, f.x, f.y, f.size)) return true;
      f.from = f.kind; f.kind = BOX; boxes.push(f);
      return false;
    });

    var groups = [];
    var sizeRef = {}; // 종류 → { auto: 자동 기준 크기, ref: 쓴 기준 크기, adj: 단계 } (화면에 표시)
    kinds.forEach(function (k) {
      if (auto[k]) { groups.push([k]); return; } // 凡例の 大きさが 無い → 1 つで 組
      // 大きさ 5% 以内 + 同じ 外形 (凸包 IoU ≥ 0.9。● ○ ⊗ は 組 (0.96〜)、◇ と ▼ は 別 (0.54) = 439097.pdf、× と ● も 別 = 441260-3.pdf)
      var g = groups.find(function (g) {
        return !auto[g[0]] && Math.abs(Lsize[g[0]] - Lsize[k]) / Lsize[k] < 0.05 && iou(L[g[0]][0].hm, L[k][0].hm) >= 0.9;
      });
      if (g) g.push(k); else groups.push([k]);
    });
    var keep = [];
    groups.forEach(function (g) {
      var xs = found.filter(function (f) { return g.indexOf(f.kind) >= 0; });
      if (!xs.length) return;
      var cnt = {}, order = [];
      xs.forEach(function (f) { var b = rhe(f.size * 2) / 2; if (!(b in cnt)) { cnt[b] = 0; order.push(b); } cnt[b]++; });
      // 基準 = ±20% の 中に いちばん 多く 入る 大きさ (0.5pt 刻みの 1 つだけで 比べると、459819.pdf の 小さい 黒い点 1.5pt 218 が
      // 本当の 記号 3.5pt 211 + 3.0pt 22 に 勝って しまう)
      var win = {};
      order.forEach(function (b) { win[b] = 0; xs.forEach(function (f) { if (Math.abs(f.size - b) <= 0.2 * b) win[b]++; }); });
      var mode = order.reduce(function (a, b) { return win[b] > win[a] || (win[b] === win[a] && cnt[b] > cnt[a]) ? b : a; });
      // 크기 조절: 이 묶음의 종류에 단계가 있으면 기준 = 가장 많은 크기 + 단계 × 범례 크기의 10% (최소 0.3pt)
      var adj = 0;
      g.forEach(function (k) { if (adjOf(k)) adj = adjOf(k); });
      var auto0 = mode;
      if (adj) mode = Math.max(0.3, mode + 0.1 * adj * Lsize[g[0]]);
      g.forEach(function (k) { sizeRef[k] = { auto: Math.round(auto0 * 1000) / 1000, ref: Math.round(mode * 1000) / 1000, adj: adj }; });
      xs.forEach(function (f) {
        // 同じ 種類の 最頻の 大きさ ±20% (利用者の要望。前は ±30%)。見本で 見つけた 記号は 見本の 大きさ ±20% でも
        if (Math.abs(f.size - mode) / mode <= 0.2 || (f.sample > 0 && Math.abs(f.size - f.sample) / f.sample <= 0.2)) keep.push(f);
      });
    });
    boxes.forEach(function (f) { keep.push(f); });
    keep.sort(function (a, b) { return b.score - a.score; });
    var out = [];
    keep.forEach(function (f) {
      // 同じ 記号の 重なり。小さい 記号は 大きさの 0.6 倍まで (「××」1.4pt 離れ・× 0.96pt = 439097.pdf)
      var dd = Math.min(1.5, 0.6 * Math.max(f.size, 1));
      // 外形 (bb) が 違えば 別の 記号 (◀ と ▲ が 0.7pt ずれて 重ねて 描いてある = 2 個、439095.pdf)
      function sameBB(o) {
        if (!o.bb || !f.bb) return true;
        var e = 0.1 * Math.max(f.size, 1);
        for (var k = 0; k < 4; k++) if (Math.abs(o.bb[k] - f.bb[k]) > e) return false;
        return true;
      }
      if (out.some(function (o) { return o.kind === f.kind && Math.abs(o.x - f.x) < dd && Math.abs(o.y - f.y) < dd && sameBB(o); })) return;
      out.push(f);
    });
    var counts = {};
    leg2.forEach(function (e) { counts[e.kind] = 0; });
    counts[BOX] = 0;
    out.forEach(function (o) { counts[o.kind]++; });
    var legend = leg2.map(function (e) { return Object.assign({ kind: e.kind, label: e.label, count: counts[e.kind], missing: !!e.missing, auto: !!e.auto }, sizeRef[e.kind] ? { sizeRef: sizeRef[e.kind], lsize: Math.round((Lsize[e.kind] || 0) * 1000) / 1000 } : {}); });
    if (counts[BOX]) {
      var from = {};
      out.forEach(function (o) { if (o.kind === BOX) from[o.from] = true; });
      legend.push({ kind: BOX, label: '四角の中の ' + Object.keys(from).join('・') + '（アンカーではない・合計に 入れない）', count: counts[BOX], missing: false, extra: true });
    }
    return {
      legend: legend,
      total: out.length - counts[BOX],
      // [種類, x, y, 見本で 見つけた = 1]
      marks: out.map(function (o) { return [o.kind, Math.round(o.x * 100) / 100, Math.round(o.y * 100) / 100, o.sample ? 1 : 0]; }),
      box: box,
      samples: nSample + NEG.length, // 使った 見本
      excluded: excluded, // 「アンカーではない」見本で 外した 記号
      _near: near, _L: L, _Lseg: Lseg, _Lsize: Lsize, _kinds: kinds, // 画面で 直す時 (JSON には 出さない)
      _found: out, // 記号の 外形 (スリーブの 壁厚)
    };
  }

  // 数えた 結果の (x, y) (PDF pt) に いちばん 近い 記号の 束 → 見本 { seg, size, x, y, legend: 種類 → 凡例との 点数 }。r pt より 遠ければ null
  // 平らな 束 (縦・横の 幅が 長い 方の 1 割 未満 = 線 1 本・破線の 欠片)。記号の 見本に しない
  function flat(u) {
    var w = u.bb[2] - u.bb[0], h = u.bb[3] - u.bb[1];
    return Math.min(w, h) < 0.1 * Math.max(w, h);
  }
  function pickOn(res, x, y, r) {
    var best = null, bd = r;
    res._near.forEach(function (u) {
      if (flat(u)) return;
      var d = Math.hypot((u.bb[0] + u.bb[2]) / 2 - x, (u.bb[1] + u.bb[3]) / 2 - y);
      if (d <= bd) { bd = d; best = u; }
    });
    if (!best) return null;
    var s = sig(best), ls = {};
    res._kinds.forEach(function (k) {
      ls[k] = Math.max.apply(null, res._L[k].map(function (l) { return Math.round(score(s, l) * 1000) / 1000; }));
    });
    var lsz = {}; // 凡例の 記号の 大きさ (見本に 一緒に 保存 → 縮尺の 違う 図面)
    Object.keys(res._Lsize || {}).forEach(function (k) { lsz[k] = Math.round(res._Lsize[k] * 1000) / 1000; });
    return { seg: norm(best), size: Math.round(size(best) * 1000) / 1000, x: (best.bb[0] + best.bb[2]) / 2, y: (best.bb[1] + best.bb[3]) / 2, legend: ls, lsize: lsz };
  }

  // ── スリーブ: 種類 (凡例) + 壁厚 (2026-11-11 利用者の要望)
  //   壁厚 = 記号の 長い 向き (◇▽ は 壁へ 向く) に 沿って、記号に いちばん 近い 平行な 実線 2 本 (間 100〜600mm) の 間。
  //   区画貫通 の 四角は 壁の 上 (中心を 挟む 2 本)。mm = pt × 910 / 通り芯 1 スパン (モジュール 910 と みなす)。
  //   基礎の 符号 (PS3AGN-40 …) = 壁と 平行な 向きの 文字で、壁の 中心線に いちばん 近いもの (参考)
  var SLEEVE_OPTS = { rot: true, noNut: true, maxRatio: 2.6, cov: 2, closeV: true, merge: 16, th: 0.8 };
  function mmPerPt(info) { var m = span(info); return m > 0 ? 910 / m : 0; }
  // bb = 記号の 外形。壁 = 記号の 端から 外へ 進んで 最初に ある 間 140〜400mm の 平行な 線 2 本 (近い 方の 向き)。
  // 記号が 壁の 上 (区画貫通の 四角) なら 中心を 挟む 2 本
  function wallAt(walls, x, y, axis, bb, k, onWall) {
    var ls = [];
    for (var i = 0; i < walls.length; i += 4) {
      var x0 = walls[i], y0 = walls[i + 1], x1 = walls[i + 2], y1 = walls[i + 3];
      if (axis === 'y') { if (Math.abs(y0 - y1) < 0.05 && Math.min(x0, x1) - 0.5 <= x && x <= Math.max(x0, x1) + 0.5) ls.push(y0); }
      else if (Math.abs(x0 - x1) < 0.05 && Math.min(y0, y1) - 0.5 <= y && y <= Math.max(y0, y1) + 0.5) ls.push(x0);
    }
    ls.sort(function (a, b) { return a - b; });
    var u = [];
    ls.forEach(function (v) { if (!u.length || v - u[u.length - 1] > 0.3) u.push(v); });
    var lo = 140 / k, hi = 400 / k, pos = axis === 'y' ? y : x;
    var a0 = axis === 'y' ? bb[1] : bb[0], a1 = axis === 'y' ? bb[3] : bb[2], sz = a1 - a0;
    // 中心を 挟む (壁の 上の 記号 = 区画貫通 の 四角 だけ)
    for (var j = 0; onWall && j + 1 < u.length; j++) {
      if (u[j] <= pos && pos <= u[j + 1] && u[j + 1] - u[j] >= lo && u[j + 1] - u[j] <= hi) return { d: 0, a: u[j], b: u[j + 1] };
    }
    var best = null;
    // 記号の 端から 外へ: 最初の 線 = 壁の 面、そこから 140〜400mm 先の 線 = 反対の 面 (間の 中心線は 飛ばす)
    function walk(list, edge, sgn) {
      if (!list.length || Math.abs(list[0] - edge) > 1.5 * sz + 3) return null;
      // 面の すぐ 外 (0.8pt = 約 20mm 以内) の 線 (化粧の 線、457911.pdf は 15mm) は 同じ 面 → 内側の 線を 面に
      var s0 = 0;
      while (s0 + 1 < list.length && Math.abs(list[s0 + 1] - list[s0]) < 0.8) s0++;
      list = list.slice(s0);
      for (var p = 1; p < list.length; p++) {
        var g = Math.abs(list[p] - list[0]);
        if (g > hi) break;
        if (g >= lo) return { d: Math.max(0, (list[0] - edge) * sgn), a: Math.min(list[0], list[p]), b: Math.max(list[0], list[p]) };
      }
      return null;
    }
    var tol = 0.15 * sz + 0.5; // 記号の 先が 壁に 少し 入る
    var w1 = walk(u.filter(function (v) { return v >= a1 - tol; }), a1, 1);
    var w2 = walk(u.filter(function (v) { return v <= a0 + tol; }).reverse(), a0, -1);
    best = w1 && w2 ? (w1.d <= w2.d ? w1 : w2) : w1 || w2;
    return best;
  }
  function wallCode(info, axis, w, x, y) {
    var c = (w.a + w.b) / 2, best = null;
    info.texts.forEach(function (t) {
      var n = nf(t[0]).replace(/\s+/g, '');
      if (!/^P[A-Z0-9]{3,}-\d+[A-Z0-9()]*$/.test(n)) return;
      var m = t[1], fs = Math.hypot(m[0], m[1]), horiz = Math.abs(m[1]) < 0.1 * fs;
      if ((axis === 'y') !== horiz) return; // 壁と 同じ 向きの 文字
      var len = n.length * fs * 0.55;
      var tx = m[4] + (horiz ? len / 2 : 0), ty = m[5] - (horiz ? fs / 2 : len / 2) * (horiz ? 1 : (m[1] < 0 ? 1 : -1));
      var perp = axis === 'y' ? Math.abs(ty - c) : Math.abs(tx - c);
      var along = axis === 'y' ? Math.max(0, Math.abs(tx - x) - len / 2) : Math.max(0, Math.abs(ty - y) - len / 2);
      if (perp > 14) return;
      var sc = perp + along;
      if (!best || sc < best[0]) best = [sc, n];
    });
    return best ? best[1] : '';
  }
  // marks に 壁厚 (mm、10 単位) と 基礎の 符号を 足す: [種類, x, y, 見本, 壁厚, 符号]
  function addWalls(res, info, runs) {
    var k = mmPerPt(info), walls = runs.walls || [];
    res.mmPerPt = k;
    res.marks.forEach(function (m) {
      var f = res._found && res._found.find(function (o) { return Math.abs(o.x - m[1]) < 0.01 && Math.abs(o.y - m[2]) < 0.01; });
      var bb = f && f.bb || [m[1] - 3, m[2] - 3, m[1] + 3, m[2] + 3];
      var w = null, axis = null;
      var order = [(bb[3] - bb[1]) >= (bb[2] - bb[0]) ? 'y' : 'x'];
      order.push(order[0] === 'y' ? 'x' : 'y');
      var onWall = /^区画/.test(m[0]);
      for (var i = 0; i < order.length && !w; i++) { w = k ? wallAt(walls, m[1], m[2], order[i], bb, k, onWall) : null; axis = order[i]; }
      if (w) { m[4] = Math.round((w.b - w.a) * k / 10) * 10; m[5] = wallCode(info, axis, w, m[1], m[2]); }
      else { m[4] = 0; m[5] = ''; }
    });
    // 壁が 測れた スリーブが 半分 未満 = 壁が 灰の 線の 図面 (459819.pdf p7・460225.pdf p6)。測れたのは 黒い 寸法線の 間 → 全部 0
    var nw = res.marks.filter(function (m) { return m[4] > 0; }).length;
    if (nw * 2 < res.marks.length) res.marks.forEach(function (m) { m[4] = 0; m[5] = ''; });
    delete res._found;
  }
  function countSleeve(info, runs, range, samples, legRuns, legend, ref, th) {
    var leg = legend || info.sleeve;
    // 凡例が 数えない 物 (VU管 など) だけ なら 凡例 なしと 同じ: 文字で 数える
    // (2026-12-19 461559-2.pdf: 凡例は 色の 用途 と「☆ VU管」だけ、スリーブは「スリーブ φ１２５」の 文字 → 0 個 だった)
    var counts = leg && leg.filter(function (e) { return !e.skip && !e.vu; });
    if ((!counts || !counts.length) && !legend && info.stext && info.stext.length) return countSleeveText(info, runs, range, ref);
    if (!leg || !leg.length) throw new Error('配管スリーブ凡例 が 見つかりません');
    // 凡例の 記号が 薄い 灰の 線だけで 描いてある (438505-8.pdf。平面の 記号は 黒) → 灰の 束も 入れて 数える
    if (!legRuns && runs.light && runs.light.length && !legendIn(leg, runs) && legendIn(leg, runs.light)) {
      var lr = runs.concat(runs.light); lr.axis = runs.axis; lr.walls = runs.walls; lr.pz = runs.pz; runs = lr;
    }
    // 大きい 用紙 (runs.pz > 1) は 合わせる 大きさも その分 (◇ の 左右の 半分 = 20.5pt、460616.pdf p5)
    var so = Object.assign({ legend: leg }, SLEEVE_OPTS);
    if (th) so.th = th; // 3 回 確認 (最大・最小)
    // 吸われた 中の 束で 数え直すのは 数える スリーブ だけ (461388-2.pdf p2: ⊗ VU管 が 6 つ 増えて 壁が 測れない 記号が 半分を 超え 壁厚が 全部 0 に)
    so.altOk = function (k) { return sleeveCounted(k); };
    if (runs.pz > 1) so.merge = SLEEVE_OPTS.merge * runs.pz;
    // 通り芯・壁の 一点鎖線の 欠片を 外す (461388-2.pdf p2: 記号の 真ん中を 通る 一点鎖線の 欠片が 記号に 合わさって ◇ が 40φ の 形、▷ が 合わない)
    var nd = noDash(runs);
    if (nd.length < runs.length) { ['axis', 'walls', 'lwalls', 'leads', 'pz', 'light'].forEach(function (k) { nd[k] = runs[k]; }); runs = nd; }
    var res = countOn(info, runs, range, samples, legRuns, so);
    addWalls(res, info, runs);
    // 数えない 種類 (ボイド・他の 口径・区画貫通・VU管) は 見分けに だけ 使って 結果から 外す
    var skip = leg.filter(function (e) { return e.skip; }).map(function (e) { return e.kind; });
    res.legend = res.legend.filter(function (e) { return skip.indexOf(e.kind) < 0; });
    res.marks = res.marks.filter(function (m) { return skip.indexOf(m[0]) < 0; });
    // 凡例の 「水抜き」 行に 口径 (75φ) が あれば その 口径に 入れる (用途では なく 口径で 分ける、2026-12-04 利用者)
    var wl = leg.filter(function (e) { return e.kind === '水抜き'; })[0];
    var wd = wl && /(\d{2,3})\s*φ/.exec(String(wl.label || '').replace(/[ϕΦ⌀]/g, 'φ'));
    if (wd && sleeveCounted(wd[1] + 'φ')) {
      var to = wd[1] + 'φ';
      res.marks.forEach(function (m) { if (m[0] === '水抜き') m[0] = to; });
      var we = res.legend.filter(function (e) { return e.kind === '水抜き'; })[0], te = res.legend.filter(function (e) { return e.kind === to; })[0];
      if (we && te) { te.count += we.count; res.legend.splice(res.legend.indexOf(we), 1); }
      else if (we) we.kind = to;
    }
    res.total = res.marks.filter(function (m) { return m[0] !== '四角の中の記号'; }).length;
    res.mode = 'sleeve';
    return res;
  }
  // 文字の スリーブ: 範囲の 中の「台所100φ」を 口径ごとに 数える (文字 1 つ = 1 つ、2026-11-11 利用者)。
  //   marks = [口径, x, y, false, 壁厚 0 (文字の 位置では 測らない), '', 文字]。凡例 = 出てきた 口径 (大きい 順)
  // 2 枚の 図の 通り芯 (同じ 名前) で 位置を 移す: x' = a·x + b (X)、y' = c·y + d (Y)。合わない (ずれ 2pt 超) → null
  function axisFit(from, to) {
    function one(c, f) {
      var ps = [];
      (c === 'X' ? from.ax : from.ay).forEach(function (n) {
        if ((c === 'X' ? to.ax : to.ay).indexOf(n) < 0) return;
        ps.push([f(axisRect(from, n)), f(axisRect(to, n))]);
      });
      for (;;) {
        if (ps.length < 3) return null;
        var n = ps.length, sx = 0, sy = 0, sxx = 0, sxy = 0;
        ps.forEach(function (p) { sx += p[0]; sy += p[1]; sxx += p[0] * p[0]; sxy += p[0] * p[1]; });
        var a = (n * sxy - sx * sy) / (n * sxx - sx * sx), b = (sy - a * sx) / n;
        var bad = ps.filter(function (p) { return Math.abs(a * p[0] + b - p[1]) > 2; });
        if (!bad.length) return function (v) { return a * v + b; };
        // いちばん ずれた 名前を 外して もう 一度 (「X0 X0」の 2 つ目 = 実は X0.5 など)
        var worst = ps.reduce(function (m, p) { return Math.abs(a * p[0] + b - p[1]) > Math.abs(a * m[0] + b - m[1]) ? p : m; });
        ps.splice(ps.indexOf(worst), 1);
      }
      return null;
    }
    var fx = one('X', cx), fy = one('Y', cy);
    return fx && fy ? { x: fx, y: fy } : null;
  }
  function countSleeveText(info, runs, range, ref) {
    // 端の 通り芯の 外は 2.8 スパン (459958-2.pdf: Y0 の 下に 1.5 スパン 張り出した 部屋の「雨水75φ」が 引出線で 更に 外)
    var box = boxOf(info, range, 2.8);
    var marks = [];
    info.stext.forEach(function (o) {
      // 外の 壁の スリーブは 引出線で 範囲の すぐ 外に 書く (459371-スリーブ図 p2「雑排水125φ」は Y11 の 6pt 上) → 文字 2.5 個分 まで 外も
      var e = 2.5 * (o.size || 8);
      if (o.x < box[0] - e || o.x > box[2] + e || o.y < box[1] - e || o.y > box[3] + e) return;
      marks.push([o.kind, Math.round(o.x * 100) / 100, Math.round(o.y * 100) / 100, 0, 0, '', o.t]);
    });
    // 壁厚 (2026-12-03 利用者の 要望、455631.pdf p6): 同じ PDF に アンカー伏図 (ref) が あれば、文字から 引出線を たどった
    //   先の 色の 四角 (□に ×、壁を 横切る) の 位置を 通り芯で アンカー伏図に 移し、そこの 壁 (中心を 挟む 平行な 線 2 本、
    //   140〜400mm) を 測る。アンカー伏図が 無ければ 数だけ (壁厚 0)
    //   → 2026-12-03 利用者: アンカー伏図の 外壁は 160 (内側の 線) に なり 違う、外は 220。スリーブ図 自身の 壁の 線
    //   (黒・灰 + 薄い 灰) で 測ると 外 220・中 200・180 が 正しい → スリーブ図で 測り、測れない 時だけ アンカー伏図
    var srcs = [{ walls: (runs.walls || []).concat(runs.lwalls || []), fit: { x: function (v) { return v; }, y: function (v) { return v; } }, k: mmPerPt(info) }];
    var rf = ref && ref.info && ref.walls ? axisFit(info, ref.info) : null;
    if (rf && mmPerPt(ref.info)) srcs.push({ walls: ref.walls, fit: rf, k: mmPerPt(ref.info), ref: true });
    var usedRef = false;
    if (srcs[0].k) {
      var Z = runs.pz || 1;
      var boxes = (Array.isArray(runs) ? runs : []).filter(function (u) {
        var w = u.bb[2] - u.bb[0], h = u.bb[3] - u.bb[1];
        return u.c && u.c !== '*' && u.c[0] !== 'g' && u.seg.length >= 12 && Math.max(w, h) >= 3 * Z && Math.max(w, h) <= 20 * Z;
      });
      var L = runs.leads || [];
      var near = function (u, x, y, e) { return x >= u.bb[0] - e && x <= u.bb[2] + e && y >= u.bb[1] - e && y <= u.bb[3] + e; };
      marks.forEach(function (m, i) {
        var o = info.stext.filter(function (t) { return t.t === m[6] && Math.abs(t.x - m[1]) < 0.01 && Math.abs(t.y - m[2]) < 0.01; })[0];
        if (!o || !o.ends) return;
        // 下線の 両端から 線を つないで たどる (端が 0.6pt 以内で つながる、6 本 まで)
        var e0 = Math.max(1.5, 0.5 * o.size), pts = [], seen = {}, hit = null;
        for (var s0 = 0; s0 < L.length; s0 += 4) for (var q = 0; q < 2; q++) {
          var px = L[s0 + 2 * q], py = L[s0 + 2 * q + 1];
          if (Math.hypot(px - o.ends[0], py - o.ends[1]) < e0 || Math.hypot(px - o.ends[2], py - o.ends[3]) < e0) { pts.push([L[s0 + 2 - 2 * q], L[s0 + 3 - 2 * q], 0]); seen[s0] = true; }
        }
        for (var h = 0; h < pts.length && !hit; h++) {
          var P = pts[h];
          hit = boxes.filter(function (u) { return near(u, P[0], P[1], 0.8); })[0] || null;
          // 四角が 束に ならなかった (455631 p6 X14・Y7) → 先の 点を 囲む 短い 色の 線 3 本 以上 = 四角
          if (!hit && Math.hypot(P[0] - o.ends[0], P[1] - o.ends[1]) > e0 && Math.hypot(P[0] - o.ends[2], P[1] - o.ends[3]) > e0) {
            var qb = [Infinity, Infinity, -Infinity, -Infinity], qn = 0;
            for (var s2 = 0; s2 < L.length; s2 += 4) {
              var lx0 = Math.min(L[s2], L[s2 + 2]), lx1 = Math.max(L[s2], L[s2 + 2]), ly0 = Math.min(L[s2 + 1], L[s2 + 3]), ly1 = Math.max(L[s2 + 1], L[s2 + 3]);
              if (Math.max(lx1 - lx0, ly1 - ly0) > 12 * Z || lx0 > P[0] + 8 * Z || lx1 < P[0] - 8 * Z || ly0 > P[1] + 8 * Z || ly1 < P[1] - 8 * Z) continue;
              qb = [Math.min(qb[0], lx0), Math.min(qb[1], ly0), Math.max(qb[2], lx1), Math.max(qb[3], ly1)]; qn++;
            }
            if (qn >= 3 && near({ bb: qb }, P[0], P[1], 0.8) && Math.max(qb[2] - qb[0], qb[3] - qb[1]) <= 20 * Z) hit = { bb: qb };
          }
          if (hit || P[2] >= 6) continue;
          for (var s1 = 0; s1 < L.length; s1 += 4) {
            if (seen[s1]) continue;
            for (var q2 = 0; q2 < 2; q2++) {
              if (Math.hypot(L[s1 + 2 * q2] - P[0], L[s1 + 2 * q2 + 1] - P[1]) < 0.6) { seen[s1] = true; pts.push([L[s1 + 2 - 2 * q2], L[s1 + 3 - 2 * q2], P[2] + 1]); }
            }
          }
        }
        // 引出線が 無い (文字が 四角の すぐ 横)
        if (!hit) hit = boxes.filter(function (u) { return near(u, m[1], m[2], 1.5 * o.size); })[0] || null;
        if (!hit) return;
        srcs.some(function (sc) {
          var f = sc.fit, bb = [f.x(hit.bb[0]), f.y(hit.bb[1]), f.x(hit.bb[2]), f.y(hit.bb[3])];
          bb = [Math.min(bb[0], bb[2]), Math.min(bb[1], bb[3]), Math.max(bb[0], bb[2]), Math.max(bb[1], bb[3])];
          var x = (bb[0] + bb[2]) / 2, y = (bb[1] + bb[3]) / 2, w = null;
          // 四角の 長い 向きが 壁の 厚さの 向き
          var axes = bb[3] - bb[1] >= bb[2] - bb[0] ? ['y', 'x'] : ['x', 'y'];
          axes.some(function (a) { w = wallAt(sc.walls, x, y, a, bb, sc.k, true); return w && w.d === 0; });
          // 四角は 壁を 横切る (長さ ≒ 壁厚) → 四角より 1.15 倍 超 広い 間は 壁で ない (459371 p2: 点線の 部屋の 枠 370)
          var lw = Math.max(bb[2] - bb[0], bb[3] - bb[1]);
          if (!(w && w.d === 0) || w.b - w.a > 1.15 * lw) return false;
          m[4] = Math.round((w.b - w.a) * sc.k / 10) * 10;
          if (sc.ref) usedRef = true;
          return true;
        });
        m[7] = [Math.round((hit.bb[0] + hit.bb[2]) * 50) / 100, Math.round((hit.bb[1] + hit.bb[3]) * 50) / 100];
      });
    }
    // 文字の 確認 (3 回 確認の 代わり): 範囲の 中の 数えなかった「…125φ…」の 文字 → checks [x, y, '', 口径, 'text', 文字]
    var checks = [];
    (info.stext.skipped || []).forEach(function (o) {
      var e = 2.5 * (o.size || 8);
      if (o.x < box[0] - e || o.x > box[2] + e || o.y < box[1] - e || o.y > box[3] + e) return;
      checks.push([Math.round(o.x * 100) / 100, Math.round(o.y * 100) / 100, '', o.kind, 'text', o.t]);
    });
    checks.sort(function (a, b) { return a[1] - b[1] || a[0] - b[0]; });
    var kinds = [];
    marks.forEach(function (m) { if (kinds.indexOf(m[0]) < 0) kinds.push(m[0]); });
    kinds.sort(function (a, b) { return parseInt(b, 10) - parseInt(a, 10); });
    var res = {
      legend: kinds.map(function (k) { return { kind: k, label: k + '（文字）', count: marks.filter(function (m) { return m[0] === k; }).length }; }),
      marks: marks, total: marks.length, box: box, samples: 0, excluded: [], mode: 'sleeve', text: true, usedRef: usedRef,
      mmPerPt: mmPerPt(info), _near: [], _L: {}, _Lseg: {}, _Lsize: {}, _kinds: [],
      checks: checks, textCheck: true, stroked: info.stroked || 0, strokedHow: info.strokedHow || '',
    };
    return res;
  }
  // 凡例の 文字の 左に 記号の 束が ある 種類が 半分 以上 (countOn の 凡例の 探し方と 同じ)
  function legendIn(leg, rs) {
    var n = leg.filter(function (e) {
      var r = e.r, h = r.y1 - r.y0;
      return rs.some(function (u) { return u.bb[2] <= r.x0 + 0.5 && u.bb[0] >= r.x0 - 3 * h && Math.abs((u.bb[1] + u.bb[3]) / 2 - cy(r)) < h; });
    }).length;
    return n > 0 && n * 2 >= leg.length;
  }
  // (x, y) の 壁厚 (画面で 足した スリーブ)。[壁厚, 符号]
  function wallAtPoint(info, runs, x, y) {
    var k = mmPerPt(info);
    if (!k) return [0, ''];
    var best = null;
    ['y', 'x'].forEach(function (a) {
      var w = wallAt(runs.walls || [], x, y, a, [x - 3, y - 3, x + 3, y + 3], k, true);
      if (w && (!best || w.d < best[0].d)) best = [w, a];
    });
    return best ? [Math.round((best[0].b - best[0].a) * k / 10) * 10, wallCode(info, best[1], best[0], x, y)] : [0, ''];
  }

  // ── JWW (web/anchor/jww.js で 読んだ 図形): PDF と 同じ 図面を JWW でも 数えて 比べる (2026-11-11 利用者の要望)
  //   1. JWW の 図面の mm → PDF pt: 両方の 通り芯の 名前 (X0・Y0 …) の 位置で 合わせる (縦横の 入れ替え・反転も)
  //   2. JWW に 凡例 (アンカーボルト …型) が あれば その 凡例、無ければ PDF の 凡例 (記号は PDF の 束) で 数える
  //   3. 数え方は PDF と 同じ (countOn)。結果を 位置で 比べる (同じ 種類で 2pt 以内 = 同じ 記号)
  function fitJww(info, labels) {
    // PDF の 通り芯の 名前 → 位置。同じ 位置の 重ね書きは 1 つ、違う 位置に 2 つ 以上 (「X10」「.5」と 分かれた X10.5 の「X10」など) は 使わない
    var pos = {};
    info.marks.forEach(function (m) {
      var n = m.name, x = cx(m.r), y = cy(m.r), l = pos[n] = pos[n] || [];
      if (!l.some(function (o) { return Math.abs(o[0] - x) < 1 && Math.abs(o[1] - y) < 1; })) l.push([x, y]);
    });
    var X = [], Y = [];
    Object.keys(labels).forEach(function (n) {
      if (!pos[n] || pos[n].length !== 1) return;
      if (n[0] === 'X') X.push([labels[n], pos[n][0][0]]);
      else Y.push([labels[n], pos[n][0][1]]);
    });
    if (X.length < 2 || Y.length < 2) throw new Error('JWW と PDF に 同じ 通り芯の 名前が 足りません（X ' + X.length + '・Y ' + Y.length + '）');
    function lsq1(ps, key) { // v = a u + b
      var n = ps.length, su = 0, sv = 0, suu = 0, suv = 0;
      ps.forEach(function (q) { var u = q[0][key], v = q[1]; su += u; sv += v; suu += u * u; suv += u * v; });
      var d = n * suu - su * su;
      if (Math.abs(d) < 1e-9) return null;
      var a = (n * suv - su * sv) / d, b = (sv - a * su) / n, e = 0, w = -1;
      ps.forEach(function (q, i) { var r = Math.abs(a * q[0][key] + b - q[1]); if (r > e) { e = r; w = i; } });
      return { a: a, b: b, e: e, worst: w };
    }
    // ずれの 大きい 名前を 1 つずつ 外す (3 分の 1 まで、2 つは 残す)。
    // 459371.pdf: 「X7.5」「Y1.5」など 半端の 名前の 中心が 4pt ほど ずれて いる (JWW は ずれて いない)
    function lsq(ps, key) {
      var f = lsq1(ps, key), drop = 0, max = Math.floor(ps.length / 3);
      while (f && f.e > 1.5 && drop < max && ps.length > 2) {
        ps = ps.filter(function (_, i) { return i !== f.worst; });
        drop++;
        f = lsq1(ps, key);
      }
      if (f) f.drop = drop;
      return f;
    }
    var best = null;
    [['x', 'y'], ['y', 'x']].forEach(function (k) {
      var fx = lsq(X, k[0]), fy = lsq(Y, k[1]);
      if (!fx || !fy) return;
      var e = Math.max(fx.e, fy.e), ratio = Math.abs(fx.a) / Math.abs(fy.a);
      if (ratio < 0.97 || ratio > 1.03) return;
      if (!best || e < best.e) best = { kx: k[0], ky: k[1], fx: fx, fy: fy, e: e };
    });
    if (!best) throw new Error('JWW と PDF の 通り芯の 位置が 合いません（違う 図面？）');
    var span0 = span(info) || 30;
    if (best.e > Math.max(2, 0.1 * span0)) throw new Error('JWW と PDF の 通り芯の 位置が 合いません（ずれ ' + best.e.toFixed(1) + 'pt。違う 図面？）');
    var T = function (x, y) {
      var o = { x: x, y: y };
      return [best.fx.a * o[best.kx] + best.fx.b, best.fy.a * o[best.ky] + best.fy.b];
    };
    return { T: T, scale: Math.abs(best.fx.a), err: best.e, nx: X.length, ny: Y.length, swap: best.kx === 'y' };
  }

  // 2 つの 束の ずれ (b → a) の 中央値 [dx, dy]。近くに 同じ 大きさの 束が 20 個 未満なら null
  function nudge(a, b) {
    var G = 5, grid = {};
    a.forEach(function (u) {
      var x = (u.bb[0] + u.bb[2]) / 2, y = (u.bb[1] + u.bb[3]) / 2, k = Math.floor(x / G) + ',' + Math.floor(y / G);
      (grid[k] = grid[k] || []).push([x, y, size(u)]);
    });
    var dx = [], dy = [];
    b.forEach(function (u) {
      var x = (u.bb[0] + u.bb[2]) / 2, y = (u.bb[1] + u.bb[3]) / 2, s = size(u), best = null;
      var gx = Math.floor(x / G), gy = Math.floor(y / G);
      for (var i = -1; i <= 1; i++) for (var j = -1; j <= 1; j++) {
        (grid[(gx + i) + ',' + (gy + j)] || []).forEach(function (q) {
          if (Math.abs(q[2] - s) > 0.3 * s) return;
          var d = Math.hypot(q[0] - x, q[1] - y);
          if (d < 4 && (!best || d < best[0])) best = [d, q[0] - x, q[1] - y];
        });
      }
      if (best) { dx.push(best[1]); dy.push(best[2]); }
    });
    if (dx.length < 20) return null;
    function med(v) { v.sort(function (p, q) { return p - q; }); return v[v.length >> 1]; }
    return [med(dx), med(dy), dx.length];
  }

  // JWW の 中の どの 図面か: 通り芯の 文字の 組 (jww.axisLabelGroups) ごとに PDF に 合わせ、
  // 小さい 図形 (記号) が PDF と 重なる 数 が 一番 多い 組 (同じなら ずれが 小さい 組)。
  // 459371.jww: アンカー伏図 と 杭伏図 が 同じ 通り芯 → 名前だけでは 決まらない (2026-11-12)
  function pickJwwFit(jww, doc, pdf) {
    var groups = jww.axisLabelGroups ? jww.axisLabelGroups(doc) : [jww.axisLabels(doc)];
    var best = null, firstErr = null;
    groups.forEach(function (labels) {
      var f;
      try { f = fitJww(pdf.info, labels); } catch (e) { firstErr = firstErr || e; return; }
      var d = groups.length > 1 ? nudge(pdf.runs, jww.runsOf(doc, f.T)) : null;
      f.hits = d ? d[2] : 0;
      if (!best || f.hits > best.hits || (f.hits === best.hits && f.err < best.err)) best = f;
    });
    if (!best) throw firstErr || new Error('JWW と PDF に 同じ 通り芯の 名前が 足りません');
    return best;
  }

  // JWW を 数える。pdf = { info, runs } (同じ 図面の PDF を 数えた 時の もの)
  // mode = 'sleeve' → スリーブ (凡例 = 配管スリーブ凡例、壁厚も)
  function countJww(jww, doc, pdf, range, samples, draw, mode) {
    // (スリーブ: 凡例の 無い 図面は 文字で 数える → JWW の 文字で)
    var fit = pickJwwFit(jww, doc, pdf);
    // 通り芯の 文字の 中心は PDF と JWW で 少し 違う (文字の 幅の 見積り。457911 で 2.7pt) →
    // 小さい 図形 (記号) どうしの ずれの 中央値で 直す (2 回)
    var shift = [0, 0], T0 = fit.T;
    for (var it = 0; it < 2; it++) {
      var d = nudge(pdf.runs, jww.runsOf(doc, function (x, y) { var q = T0(x, y); return [q[0] + shift[0], q[1] + shift[1]]; }));
      if (!d) break;
      shift[0] += d[0]; shift[1] += d[1];
    }
    fit.T = function (x, y) { var q = T0(x, y); return [q[0] + shift[0], q[1] + shift[1]]; };
    fit.shift = shift;
    var runs = jww.runsOf(doc, fit.T, draw);
    var items = jww.textItemsOf(doc, fit.T);
    var sleeve = mode === 'sleeve';
    var leg = sleeve ? sleeveLegendOf(items, textLines(items)) : legendOf(textLines(items));
    var fromJww = !!(leg && leg.length && leg.some(function (e) {
      var r = e.r, h = r.y1 - r.y0;
      return runs.some(function (u) { return u.bb[2] <= r.x0 + 0.5 && u.bb[0] >= r.x0 - 3 * h && Math.abs((u.bb[1] + u.bb[3]) / 2 - cy(r)) < h; });
    }));
    var info = fromJww ? Object.assign({}, pdf.info, { legend: leg }) : pdf.info;
    var res = sleeve
      ? countSleeve(Object.assign({}, pdf.info, { stext: jwwSleeveTexts(doc, fit.T) }), runs, range, samples, fromJww ? runs : pdf.runs, fromJww ? leg : null)
      : countOn(info, runs, range, samples, fromJww ? runs : pdf.runs);
    delete res._found;
    res.legendFrom = fromJww ? 'jww' : 'pdf';
    res.fit = { scale: Math.round(fit.scale * 1000) / 1000, err: Math.round(fit.err * 100) / 100, nx: fit.nx, ny: fit.ny, swap: fit.swap,
      shift: [Math.round(fit.shift[0] * 100) / 100, Math.round(fit.shift[1] * 100) / 100] };
    res.T = fit.T;
    return res;
  }

  // PDF と JWW の 結果を 比べる (marks = [種類, x, y …]、PDF pt)。d = 同じ 記号と みなす 距離
  function compareMarks(a, b, d) {
    d = d || 2;
    var used = b.map(function () { return false; });
    var same = 0, kindDiff = [], onlyA = [];
    function near(m, o) { return Math.abs(m[1] - o[1]) < d && Math.abs(m[2] - o[2]) < d; }
    a.forEach(function (m) {
      var j = b.findIndex(function (o, i) { return !used[i] && o[0] === m[0] && near(m, o); });
      if (j >= 0) { used[j] = true; same++; return; }
      j = b.findIndex(function (o, i) { return !used[i] && near(m, o); });
      if (j >= 0) { used[j] = true; kindDiff.push([m[0], b[j][0], m[1], m[2]]); return; }
      onlyA.push(m);
    });
    var onlyB = b.filter(function (o, i) { return !used[i]; });
    return { same: same, kindDiff: kindDiff, onlyA: onlyA, onlyB: onlyB };
  }

  var api = { axisFit: axisFit, scanText: scanText, collector: collector, boxOf: boxOf, countOn: countOn, boxed: boxed, pickOn: pickOn,
    fitJww: fitJww, countJww: countJww, compareMarks: compareMarks, countSleeve: countSleeve, wallAtPoint: wallAtPoint, strokeText: strokeText, withStrokeText: withStrokeText, imageGlyphs: imageGlyphs, imageText: imageText,
    _sig: sig, _score: score, _rotSig: rotSig, _split: split, triCheck: triCheck, _turn: turn, _clusterRuns: clusterRuns };
  if (typeof module === 'object' && module.exports) module.exports = api;
  if (typeof window === 'undefined') return;

  // ── ブラウザ
  var base = (document.currentScript && document.currentScript.src || '').replace(/[^/]*$/, '');
  var lib = null, doc = null, infos = {};
  function loadLib() {
    if (lib) return lib;
    lib = new Promise(function (ok, ng) {
      var s = document.createElement('script');
      s.src = base + 'pdf.min.js';
      s.onload = function () {
        var p = window.pdfjsLib || window['pdfjs-dist/build/pdf'];
        if (!p) return ng(new Error('pdf.js が 読めません'));
        p.GlobalWorkerOptions.workerSrc = base + 'pdf.worker.min.js';
        ok(p);
      };
      s.onerror = function () { lib = null; ng(new Error('pdf.js が 読めません')); };
      document.head.appendChild(s);
    });
    return lib;
  }
  function info(p, n) {
    if (!infos[n]) {
      infos[n] = doc.getPage(n).then(function (page) {
        // 図面の 文字が 線の PDF (文字が 少ない ページ) は 線の 字を 読んで 足す (withStrokeText)
        return page.getTextContent().then(function (tc) { return withStrokeText(p, page, tc); }).then(function (tc) {
          var r = { page: page, info: scanText(p, page, tc) };
          r.info.stroked = tc.stroked || 0;
          r.info.strokedHow = tc.strokedHow || '';
          page.cleanup();
          return r;
        });
      });
    }
    return infos[n];
  }

  // 図形の命令を 流れてくる まとまりごとに 処理する (pdf.js は 普通 全部を 貯める: 大きな図面で 数百 MB)。
  // pdf.js の 内部 _renderPageChunk に 割り込み、空の まとまりを 渡す (完了の 処理は そのまま)
  function stream(p, page, col) {
    var orig = page._renderPageChunk;
    if (typeof orig !== 'function') throw new Error('pdf.js の 版が 違います');
    var done = 0;
    page._renderPageChunk = function (chunk, st) {
      col.feed(chunk.fnArray, chunk.argsArray);
      done += chunk.fnArray.length;
      root.aiwaAnchorStatus = '図形を 読んでいます… ' + Math.round(done / 10000) + ' 万';
      return orig.call(this, { fnArray: [], argsArray: [], length: 0, lastChunk: chunk.lastChunk, separateAnnots: chunk.separateAnnots }, st);
    };
    function end() { page._renderPageChunk = orig; page.cleanup(); }
    return page.getOperatorList({ intent: 'print' }).then(function () { end(); return col.done(); }, function (e) { end(); throw e; });
  }

  // pdf.js の 作業用の メモリ (フォント・ページの 解析結果) を 捨てる (メモリの 少ない PC)
  function free() {
    return doc ? doc.cleanup().catch(function () {}) : Promise.resolve();
  }

  // PDF を開いて ページ一覧 (凡例のある ページ = アンカー伏図 の 候補)。
  // only = ページ番号 (指定すると その ページだけ 調べる = 速い。凡例・通り芯が 無ければ 全部の ページ)
  root.aiwaAnchorStatus = '';
  root.aiwaAnchorOpen = function (bytes, only) {
    root.aiwaAnchorStatus = 'PDF の 読み込みの 準備…';
    return loadLib().then(function (p) {
      if (doc) { doc.destroy(); doc = null; }
      infos = {};
      // 写しを 渡す: pdf.js は data の バッファを worker に 移す (元の 配列が 空に なる) → 「正解として 登録」で 送る 図面が
      // 空 (empty file) に なり R2 に 保存されなかった (460588・460596、2026-12-03)
      return p.getDocument({ data: bytes.slice(), cMapUrl: base + 'cmaps/', cMapPacked: true }).promise.then(function (d) {
        doc = d;
        var list = [], n = 1, asked = only > 0 && only <= doc.numPages ? only : 0;
        function item(k, i) { return { page: k, title: i.title, legend: !!(i.legend && i.legend.length), sleeve: !!(i.sleeve && i.sleeve.length) || (i.stext || []).length >= 8, ax: i.ax, ay: i.ay }; }
        function done(extra) {
          return free().then(function () { var o = { pages: list, numPages: doc.numPages }; for (var k in extra) o[k] = extra[k]; return JSON.stringify(o); });
        }
        function next() {
          if (n > doc.numPages) return done(asked ? { asked: asked, askedOk: false } : {});
          var k = n++;
          root.aiwaAnchorStatus = 'ページを 調べています… ' + k + ' / ' + doc.numPages;
          return info(p, k).then(function (r) {
            list.push(item(k, r.info));
            return next();
          });
        }
        if (!asked) return next();
        root.aiwaAnchorStatus = asked + ' ページを 調べています…';
        return info(p, asked).then(function (r) {
          var it = item(asked, r.info);
          if ((it.legend || it.sleeve) && it.ax.length >= 2 && it.ay.length >= 2) { list.push(it); return done({ asked: asked, askedOk: true }); }
          return next(); // 指定の ページに 凡例・通り芯 が 無い → 全部の ページ
        });
      });
    });
  };

  // 数えて 確認用の画像 (範囲の 図 + 数えた記号に 色の丸) を付ける。図は pdf.js で 描かず 同じ 流れの中で 描く
  var last = null; // 最後に 数えた 結果 (画面で 直す時。図形の 束も 持つ = 見本を 足して すぐ 数え直せる)
  function colors(res) {
    var col = ['#ff0000', '#0000ff', '#00aa00', '#ff00ff', '#ff8c00', '#800080'];
    res.legend.forEach(function (e, i) { e.color = col[i % col.length]; });
  }
  function keep(res, src) {
    last = { info: src.info, runs: src.runs, range: src.range, ref: src.ref, view: src.view || (last && last.view), mode: src.mode || (last && last.mode), _near: res._near, _L: res._L, _Lseg: res._Lseg, _Lsize: res._Lsize, _kinds: res._kinds };
    delete res._near; delete res._L; delete res._Lseg; delete res._Lsize; delete res._kinds; delete res._found;
  }
  // 3 回 確認 (2026-12-09 利用者の 要望): 基準 0.85 の 結果を 最大 0.90・最小 0.80 と 比べ、違う 所を 人が 確かめる。
  // スリーブ (sleeve = true) は 基準 0.8 → 最大 0.85・最小 0.75 (文字 方式は 形を 比べないので 無し)
  // checks = [x, y, 基準の 種類 ('' = 数えない), 比べた 方の 種類 ('' = 数えない), 'max' | 'min']
  //   max = 基準は 数え 最大では 消える (形が 少し 違う)、min = 最小で 消える・増える・種類が 変わる (⊠ と 重なった ◀ など)
  function triCheck(info, runs, range, samples, res, sleeve, ref) {
    if (sleeve && !(info.sleeve && info.sleeve.length)) return res; // 文字 方式
    var TH_B = sleeve ? SLEEVE_OPTS.th : TH0, TH_MAX = Math.round((TH_B + 0.05) * 100) / 100, TH_MIN = Math.round((TH_B - 0.05) * 100) / 100; // node (試験) でも 使う → 関数の 中
    function run(th) { return sleeve ? countSleeve(info, runs, range, samples, undefined, undefined, ref, th) : countOn(info, runs, range, samples, undefined, { th: th }); }
    var BOX = '四角の中の記号';
    function list(xs) { return xs.filter(function (m) { return m[0] !== BOX; }); }
    function at(m, xs) { // 同じ 場所の 記号: 同じ 種類は 3pt、違う 種類は 1pt (隣の 記号 = ◀ の 横の IT22S を 種類違いに しない)
      var o = null;
      for (var i = 0; i < xs.length; i++) {
        var dx = Math.abs(xs[i][1] - m[1]), dy = Math.abs(xs[i][2] - m[2]);
        if (xs[i][0] === m[0] && dx < 3 && dy < 3) return xs[i];
        if (!o && dx < 1 && dy < 1) o = xs[i];
      }
      return o;
    }
    var rh = run(TH_MAX), rl = run(TH_MIN);
    var hi = rh.marks, lo = rl.marks;
    // 画面の 「基準 / 最小 / 最大」 の 数 (スリーブは 画面の 合計と 同じく VU管・区画貫通 を 除く)
    function cnt(r) { return sleeve ? r.marks.filter(function (m) { return m[0] !== '四角の中の記号' && m[0] !== 'VU管' && !/^区画/.test(m[0]); }).length : r.total; }
    res.triTotal = { base: cnt(res), max: cnt(rh), min: cnt(rl) };
    var base = list(res.marks), out = [];
    function add(x, y, a, b, why) {
      if (out.some(function (c) { return Math.abs(c[0] - x) < 3 && Math.abs(c[1] - y) < 3; })) return;
      out.push([Math.round(x * 100) / 100, Math.round(y * 100) / 100, a, b, why]);
    }
    base.forEach(function (m) {
      var h = at(m, list(hi)), l = at(m, lo);
      if (!h || h[0] !== m[0]) add(m[1], m[2], m[0], h ? h[0] : '', 'max');
      else if (!l || l[0] !== m[0]) add(m[1], m[2], m[0], l && l[0] !== BOX ? l[0] : '', 'min');
    });
    list(lo).forEach(function (m) { if (!at(m, base)) add(m[1], m[2], '', m[0], 'min'); });
    list(hi).forEach(function (m) { if (!at(m, base)) add(m[1], m[2], '', m[0], 'max'); });
    out.sort(function (a, b) { return a[1] - b[1] || a[0] - b[0]; });
    // 基準では 数えず 最小 (最大) で 数えた 所も 数える (2026-12-18 利用者の要望: 確かめを 押さず 全部 数えて あいまいな 所は 四角。
    //   インサートナット M-8 が 7 つ 漏れた)。種類は 比べた 方の 種類、壁厚も その 結果の もの
    out.forEach(function (c) {
      if (c[2] !== '') return;
      var m = at([c[3], c[0], c[1]], list(lo)) || at([c[3], c[0], c[1]], list(hi));
      if (!m || m[0] !== c[3]) return;
      res.marks.push(m.slice());
      var e = res.legend.filter(function (x) { return x.kind === m[0]; })[0];
      if (e) e.count++;
      if (m[0] !== BOX) res.total++;
    });
    res.added = out.filter(function (c) { return c[2] === ''; }).length;
    res.checks = out;
    res.th = [TH_B, TH_MAX, TH_MIN];
    return res;
  }
  // 最後に 数えた 図を 見本を 変えて 数え直す (図は 作らない。速い)
  root.aiwaAnchorRecount = function (samplesJson) {
    if (!last) throw new Error('数えた 結果が ありません');
    var samples = [];
    try { samples = JSON.parse(samplesJson || '[]'); } catch (e) { samples = []; }
    var res = last.mode === 'sleeve' ? countSleeve(last.info, last.runs, last.range, samples, undefined, undefined, last.ref) : countOn(last.info, last.runs, last.range, samples);
    triCheck(last.info, last.runs, last.range, samples, res, last.mode === 'sleeve', last.ref);
    colors(res);
    keep(res, last);
    return JSON.stringify(res);
  };
  // mode = 'sleeve' → スリーブ算出 (配管スリーブ凡例・壁厚)
  root.aiwaAnchorCount = function (n, x0, x1, y0, y1, samplesJson, mode) {
    var sleeve = mode === 'sleeve';
    return loadLib().then(function (p) {
      if (!doc) throw new Error('PDF が 開かれていません');
      return info(p, n).then(function (r) {
        var range = [x0, x1, y0, y1];
        var b = boxOf(r.info, range);
        var M = 20, ox = b[0] - M, oy = b[1] - M, W = b[2] - b[0] + 2 * M, H = b[3] - b[1] + 2 * M;
        var Z = Math.min(4.5, 2400 / Math.max(W, H)); // 長い辺 2400px まで (印刷 A3 いっぱい。画面用は 1600px に 縮める。メモリの 少ない PC)
        var cv = document.createElement('canvas');
        cv.width = Math.ceil(W * Z);
        cv.height = Math.ceil(H * Z);
        var g = cv.getContext('2d', { willReadFrequently: true }); // GPU を 使わない (画面の 描画と 取り合わない)
        g.fillStyle = '#fff'; g.fillRect(0, 0, cv.width, cv.height);
        g.strokeStyle = '#000'; g.fillStyle = '#000'; g.lineWidth = Math.max(1, Math.max(cv.width, cv.height) / 1600); g.lineJoin = 'round'; // 画面用に 縮めても 線が 薄くならない
        function X(x) { return (x - ox) * Z; }
        function Y(y) { return (y - oy) * Z; }
        function draw(cmd, bb, fill) {
          if (bb[2] < ox || bb[0] > ox + W || bb[3] < oy || bb[1] > oy + H) return;
          g.beginPath();
          for (var i = 0; i < cmd.length;) {
            var c = cmd[i++];
            if (c === 0) { g.moveTo(X(cmd[i]), Y(cmd[i + 1])); i += 2; }
            else if (c === 1) { g.lineTo(X(cmd[i]), Y(cmd[i + 1])); i += 2; }
            else if (c === 2) { g.bezierCurveTo(X(cmd[i]), Y(cmd[i + 1]), X(cmd[i + 2]), Y(cmd[i + 3]), X(cmd[i + 4]), Y(cmd[i + 5])); i += 6; }
            else g.closePath();
          }
          if (fill === 'white') { g.fillStyle = '#fff'; g.fill(); g.fillStyle = '#000'; } else if (fill) g.fill(); else g.stroke();
        }
        var ref = null;
        return stream(p, r.page, collector(p, r.page, draw, sleeve)).then(function (runs) {
          // 文字 方式の スリーブ図: 同じ PDF の アンカー伏図で 壁厚を 測る (2026-12-03 利用者の 要望。無ければ 数だけ)
          if (!(sleeve && !(r.info.sleeve && r.info.sleeve.length) && (r.info.stext || []).length)) return runs;
          var k = 0;
          function look() {
            if (++k > doc.numPages) return runs;
            if (k === n) return look();
            return info(p, k).then(function (a) {
              if (!(a.info.legend && a.info.legend.length && a.info.ax.length >= 2 && a.info.ay.length >= 2)) return look();
              if (!axisFit(r.info, a.info)) return look();
              root.aiwaAnchorStatus = 'アンカー伏図 (' + k + ' ページ) で 壁厚を 測っています…';
              return stream(p, a.page, collector(p, a.page, null, true)).then(function (ar) {
                ref = { info: a.info, walls: ar.walls, page: k };
                return runs;
              });
            });
          }
          return look();
        }).then(function (runs) {
          root.aiwaAnchorStatus = '記号を 比べています…';
          var samples = [];
          try { samples = JSON.parse(samplesJson || '[]'); } catch (e) { samples = []; }
          var res = sleeve ? countSleeve(r.info, runs, range, samples, undefined, undefined, ref) : countOn(r.info, runs, range, samples);
          root.aiwaAnchorStatus = '基準・最大・最小の 3 回 確かめています…';
          triCheck(r.info, runs, range, samples, res, sleeve, ref);
          if (ref && res.usedRef) res.wallPage = ref.page;
          delete res.usedRef;
          // 文字
          r.info.texts.forEach(function (t) {
            var m = t[1], fs = Math.hypot(m[0], m[1]);
            if (m[4] < ox - 50 || m[4] > ox + W + 50 || m[5] < oy - 50 || m[5] > oy + H + 50 || fs <= 0) return;
            g.save();
            g.translate(X(m[4]), Y(m[5]));
            g.rotate(Math.atan2(m[1], m[0]));
            g.font = (fs * Z) + 'px sans-serif';
            g.fillText(t[0], 0, 0);
            g.restore();
          });
          // 色の丸は aiwa の 画面・印刷が 描く (画面で 直せる)。図の 座標 = (x − ox) × 倍率
          colors(res);
          res.print = cv.toDataURL('image/jpeg', 0.92); // 印刷用 (PDF に そのまま 入る。PNG は Dart で 解くので 遅い)
          var k = Math.min(1, 1600 / Math.max(cv.width, cv.height)); // 画面用
          var sv = document.createElement('canvas');
          sv.width = Math.round(cv.width * k);
          sv.height = Math.round(cv.height * k);
          var sg = sv.getContext('2d');
          sg.imageSmoothingQuality = 'high';
          sg.drawImage(cv, 0, 0, sv.width, sv.height);
          res.image = sv.toDataURL('image/png');
          res.iw = sv.width;
          res.ih = sv.height;
          res.ox = ox;
          res.oy = oy;
          res.zi = Z * k; // 画面用の 図の 倍率 (px / pt)
          res.pw = cv.width;
          res.ph = cv.height;
          res.zp = Z; // 印刷用
          keep(res, { info: r.info, runs: runs, range: range, ref: ref, mode: sleeve ? 'sleeve' : 'anchor', view: { ox: ox, oy: oy, W: W, H: H, Z: Z, k: k } });
          cv.width = cv.height = sv.width = sv.height = 0;
          return free().then(function () { return JSON.stringify(res); });
        });
      });
    });
  };

  // ── JWW (任意): 開く → 最後に 数えた PDF の ページ・範囲で 数える (凡例は JWW に あれば JWW、無ければ PDF)
  var jdoc = null;
  root.aiwaAnchorJwwOpen = function (bytes) {
    if (!root.aiwaJww) throw new Error('jww.js が 読めません');
    jdoc = null;
    // DXF (2026-12-07 利用者の要望): dxf.js で JWW と 同じ 形に 読む (数え方・比べ方は JWW と 同じ)
    var b = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    var isJww = String.fromCharCode.apply(null, b.subarray(0, 8)) === 'JwwData.';
    if (!isJww && root.aiwaDxf && root.aiwaDxf.isDxf(b)) {
      var dx = root.aiwaDxf.parse(b);
      if (!dx.ents.length) throw new Error('DXF に 図形が ありません');
      jdoc = dx;
      var m = { L: 0, A: 0, T: 0, S: 0 };
      dx.ents.forEach(function (e) { m[e.t] = (m[e.t] || 0) + 1; });
      return JSON.stringify({ format: 'dxf', version: dx.version, lines: m.L, arcs: m.A, texts: m.T, solids: m.S, blocks: dx.blocks, blockError: null, unknownBlocks: dx.unknownBlocks });
    }
    var d = root.aiwaJww.parse(bytes);
    jdoc = d;
    var n = { L: 0, A: 0, T: 0, S: 0 };
    d.ents.forEach(function (e) { n[e.t] = (n[e.t] || 0) + 1; });
    return JSON.stringify({ version: d.version, lines: n.L, arcs: n.A, texts: n.T, solids: n.S, blocks: d.blocks, blockError: d.blockError, unknownBlocks: d.unknownBlocks });
  };
  root.aiwaAnchorJwwClear = function () { jdoc = null; };
  root.aiwaAnchorCountJww = function (samplesJson) {
    if (!jdoc) throw new Error('JWW が 開かれていません');
    if (!last) throw new Error('先に PDF を 数えてください');
    var samples = [];
    try { samples = JSON.parse(samplesJson || '[]'); } catch (e) { samples = []; }
    // 確認用・印刷用の 図: PDF と 同じ 範囲・倍率に JWW の 図形を 描く (座標は PDF pt に 合わせて ある)
    var v = last.view, cv = null, g = null;
    if (v) {
      cv = document.createElement('canvas');
      cv.width = Math.ceil(v.W * v.Z);
      cv.height = Math.ceil(v.H * v.Z);
      g = cv.getContext('2d', { willReadFrequently: true });
      g.fillStyle = '#fff'; g.fillRect(0, 0, cv.width, cv.height);
      g.strokeStyle = '#000'; g.fillStyle = '#000'; g.lineWidth = Math.max(1, Math.max(cv.width, cv.height) / 1600); g.lineJoin = 'round';
    }
    function X(x) { return (x - v.ox) * v.Z; }
    function Y(y) { return (y - v.oy) * v.Z; }
    function draw(P, closed, fill, bb) {
      if (!g || bb[2] < v.ox || bb[0] > v.ox + v.W || bb[3] < v.oy || bb[1] > v.oy + v.H) return;
      g.beginPath();
      P.forEach(function (q, i) { if (i) g.lineTo(X(q[0]), Y(q[1])); else g.moveTo(X(q[0]), Y(q[1])); });
      if (closed) g.closePath();
      if (fill) g.fill(); else g.stroke();
    }
    var res = countJww(root.aiwaJww, jdoc, { info: last.info, runs: last.runs }, last.range, samples, g ? draw : null, last.mode);
    colors(res);
    if (g) {
      // 文字 (回転も)
      jdoc.ents.forEach(function (e) {
        if (e.t !== 'T' || !e.s) return;
        var a = res.T(e.x1, e.y1), b = res.T(e.x2, e.y2);
        var up = res.T(e.x1 - Math.sin(e.ang * Math.PI / 180) * e.sy, e.y1 + Math.cos(e.ang * Math.PI / 180) * e.sy);
        var fs = Math.hypot(up[0] - a[0], up[1] - a[1]);
        if (!(fs > 0) || a[0] < v.ox - 50 || a[0] > v.ox + v.W + 50 || a[1] < v.oy - 50 || a[1] > v.oy + v.H + 50) return;
        g.save();
        g.translate(X(a[0]), Y(a[1]));
        g.rotate(Math.atan2(b[1] - a[1], b[0] - a[0]) || 0);
        g.font = (fs * v.Z) + 'px sans-serif';
        g.fillText(String(e.s), 0, 0);
        g.restore();
      });
      res.print = cv.toDataURL('image/jpeg', 0.92);
      var sv = document.createElement('canvas');
      sv.width = Math.round(cv.width * v.k);
      sv.height = Math.round(cv.height * v.k);
      var sg = sv.getContext('2d');
      sg.imageSmoothingQuality = 'high';
      sg.drawImage(cv, 0, 0, sv.width, sv.height);
      res.image = sv.toDataURL('image/png');
      res.iw = sv.width; res.ih = sv.height; res.ox = v.ox; res.oy = v.oy; res.zi = v.Z * v.k; res.pw = cv.width; res.ph = cv.height; res.zp = v.Z;
      cv.width = cv.height = sv.width = sv.height = 0;
    }
    delete res._near; delete res._L; delete res._Lseg; delete res._Lsize; delete res._kinds; delete res.T;
    return JSON.stringify(res);
  };

  // 最後に 数えた 図の (x, y) (PDF pt) の 記号 → 見本 (JSON。無ければ 'null')
  root.aiwaAnchorPick = function (x, y) {
    if (!last) return 'null';
    return JSON.stringify(pickOn(last, x, y, 6));
  };
  // スリーブ: 最後に 数えた 図の (x, y) の 壁厚 (JSON [mm, 基礎の 符号]。画面で 足した スリーブ)
  root.aiwaAnchorWallAt = function (x, y) {
    if (!last) return '[0,""]';
    return JSON.stringify(wallAtPoint(last.info, last.runs, x, y));
  };
  // 凡例の 記号の形 (大きさ 1 の 線。JSON)
  root.aiwaAnchorLegend = function (kind) {
    return JSON.stringify(last && last._Lseg[kind] || null);
  };
})(typeof window !== 'undefined' ? window : this);
