// JWW (Jw_cad) の 図面を 読む: アンカー算出 (anchor.js) で PDF と 同じ 図面を JWW でも 数える。
// 形式 = MFC CArchive: 見出し → 図形の 一覧 (CData…) → ブロックの 定義 (CDataList)。
//   CData: DWORD グループ, BYTE 線種, WORD 線色, WORD 線幅 (版 ≥ 351), WORD レイヤ, WORD レイヤグループ, WORD フラグ
//   CDataSen 線 (始点・終点)、CDataEnko 円・円弧 (中心, 半径, 開始角, 円弧角, 傾き, 扁平率, 全円)、CDataTen 点、
//   CDataMoji 文字 (始点・終点, 文字種, 大きさ X・Y, 間隔, 角度, フォント, 文字)、CDataSolid 塗り (4 点 / 線種 ≥ 101 = 円)、
//   CDataSunpou 寸法 (線 + 文字 [+ 補助線 2 + 点 4、版 ≥ 420])、CDataBlock ブロック (基点, 倍率 X・Y, 回転, 定義の番号)
// 読み方は ezjww (github.com/neka-nat/ezjww, MIT) の parser.rs を 参考にした。
// 座標は 図面の mm (y は 上向き)。ブロックは 展開して 返す (基点・倍率・回転を かけた 線・円・文字)
(function (root) {
  'use strict';

  function decoder(name) {
    try { return new TextDecoder(name, { fatal: name === 'utf-8' }); } catch (e) { return null; }
  }
  var U8 = decoder('utf-8'), SJ = decoder('shift_jis') || decoder('utf-8'), U16 = decoder('utf-16le');

  function parse(bytes) {
    var b = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    var dv = new DataView(b.buffer, b.byteOffset, b.byteLength);
    if (String.fromCharCode.apply(null, b.subarray(0, 8)) !== 'JwwData.') throw new Error('JWW の ファイルでは ありません');
    var version = dv.getUint32(8, true);
    var p = 0;
    function u8() { return b[p++]; }
    function u16() { var v = dv.getUint16(p, true); p += 2; return v; }
    function u32() { var v = dv.getUint32(p, true); p += 4; return v; }
    function f64() { var v = dv.getFloat64(p, true); p += 8; return v; }
    if (b.length < 32) throw new Error('JWW が 短すぎます');
    // 文字 (CString): BYTE 長さ、0xFF → WORD、WORD 0xFFFE = Unicode (UTF-16LE、長さを もう一度)。
    // ANSI は Shift_JIS (Jw_cad 8 以前)。UTF-8 で 書かれた ファイル (457911.jww) は UTF-8 として 読む
    function cstr() {
      var n = u8(), uni = false;
      if (n === 0xff) {
        n = u16();
        if (n === 0xfffe) {
          uni = true;
          n = u8();
          if (n === 0xff) { n = u16(); if (n === 0xffff) n = u32(); }
        } else if (n === 0xffff) n = u32();
      }
      if (uni) { var s = U16.decode(b.subarray(p, p + 2 * n)); p += 2 * n; return s; }
      var raw = b.subarray(p, p + n); p += n;
      var ascii = true;
      for (var i = 0; i < raw.length; i++) if (raw[i] >= 0x80) { ascii = false; break; }
      if (ascii) return String.fromCharCode.apply(null, raw);
      try { return U8.decode(raw); } catch (e) { return SJ.decode(raw); }
    }
    function count() { var w = u16(); return w === 0xffff ? u32() : w; }

    // 図形の 一覧の 始まり: 最初の 「新しい クラス」(FF FF, 版, 名前の長さ, CData…) の 前の 数
    var start = -1, fallback = -1;
    for (var i = 100; i < b.length - 20; i++) {
      if (b[i] !== 0xff || b[i + 1] !== 0xff) continue;
      var schema = b[i + 2] | (b[i + 3] << 8), L = b[i + 4] | (b[i + 5] << 8);
      if (L < 8 || L > 32 || i + 6 + L > b.length) continue;
      if (String.fromCharCode.apply(null, b.subarray(i + 6, i + 11)) !== 'CData') continue;
      var at = i - 2;
      if (i >= 6 && b[i - 6] === 0xff && b[i - 5] === 0xff) {
        var dw = dv.getUint32(i - 4, true);
        if (dw >= 0xffff && dw * 20 <= b.length) at = i - 6;
      }
      if (schema === (version & 0xffff)) { start = at; break; }
      if (fallback < 0) fallback = at;
    }
    if (start < 0) start = fallback;
    if (start < 0) throw new Error('JWW の 図形が 見つかりません');
    p = start;

    var cls = {}, pid = 1;
    function tag() { // → クラス名 (null = 空)
      var w = u16();
      if (w === 0xffff) {
        u16();
        var L = u16(), name = String.fromCharCode.apply(null, b.subarray(p, p + L)); p += L;
        cls[pid++] = name;
        return name;
      }
      var t = w === 0x7fff ? u32() : (((w & 0x8000) ? 0x80000000 : 0) | (w & 0x7fff)) >>> 0;
      if (t & 0x80000000) {
        var k = t & 0x7fffffff;
        if (!k) return null;
        if (!cls[k]) throw new Error('JWW の クラス ' + k + ' が 分かりません');
        return cls[k];
      }
      if (!t) return null;
      throw new Error('JWW の 図形の 参照は 読めません');
    }
    function base() {
      var o = { group: u32(), style: u8(), color: u16() };
      o.width = version >= 351 ? u16() : 0;
      o.layer = u16(); o.glayer = u16(); o.flag = u16();
      return o;
    }
    function sen(o) { o = o || base(); o.t = 'L'; o.x1 = f64(); o.y1 = f64(); o.x2 = f64(); o.y2 = f64(); return o; }
    function enko(o) {
      o = o || base(); o.t = 'A';
      o.cx = f64(); o.cy = f64(); o.r = f64(); o.a0 = f64(); o.da = f64(); o.tilt = f64(); o.flat = f64(); o.full = u32() !== 0;
      return o;
    }
    function ten(o) {
      o = o || base(); o.t = 'P'; o.x = f64(); o.y = f64(); u32();
      if (o.style === 100) { u32(); f64(); f64(); }
      return o;
    }
    function moji(o) {
      o = o || base(); o.t = 'T';
      o.x1 = f64(); o.y1 = f64(); o.x2 = f64(); o.y2 = f64(); o.kind = u32();
      o.sx = f64(); o.sy = f64(); o.gap = f64(); o.ang = f64();
      o.font = cstr(); o.s = cstr();
      return o;
    }
    function solid(o) {
      o = o || base();
      var v = [f64(), f64(), f64(), f64(), f64(), f64(), f64(), f64()];
      if (o.color === 10) u32();
      if (o.style >= 101) { // 円の 塗り: 中心, 半径, 扁平率, 傾き, 開始角, 円弧角
        o.t = 'A'; o.fill = true;
        o.cx = v[0]; o.cy = v[1]; o.r = v[2]; o.flat = v[3]; o.tilt = v[4]; o.a0 = v[5]; o.da = v[6]; o.full = Math.abs(v[6]) < 1e-9 || Math.abs(Math.abs(v[6]) - 2 * Math.PI) < 1e-6;
        return o;
      }
      o.t = 'S'; o.pts = [v[0], v[1], v[4], v[5], v[6], v[7], v[2], v[3]]; // 1 → 2 → 3 → 4 (4 = 「終点」)
      return o;
    }
    function block(o) {
      o = o || base(); o.t = 'B';
      o.x = f64(); o.y = f64(); o.sx = f64(); o.sy = f64(); o.rot = f64(); o.def = u32();
      return o;
    }
    function sunpou(out) {
      base();
      out.push(sen(), moji());
      if (version >= 420) {
        u16();
        out.push(sen(), sen());
        for (var k = 0; k < 4; k++) ten();
      }
    }
    function list() {
      var n = count(), out = [];
      for (var k = 0; k < n; k++) {
        var name = tag();
        if (!name) continue;
        pid++;
        if (name === 'CDataSen') out.push(sen());
        else if (name === 'CDataEnko') out.push(enko());
        else if (name === 'CDataTen') ten();
        else if (name === 'CDataMoji') out.push(moji());
        else if (name === 'CDataSolid') out.push(solid());
        else if (name === 'CDataBlock') out.push(block());
        else if (name === 'CDataSunpou') sunpou(out);
        else throw new Error('JWW の 図形 ' + name + ' は 読めません');
      }
      return out;
    }
    var ents = list();
    // ブロックの 定義 (読めなくても 図形の 一覧は 使う)
    var defs = {}, blockError = null;
    try {
      if (p < b.length - 2) {
        var n = count();
        if (n > 0 && n < 10000 && b[p] === 0 && b[p + 1] === 0 && b[p + 2] === 0xff && b[p + 3] === 0xff) p += 2; // 古い 書き方 (DWORD の 数)
        for (var k = 0; k < n && n < 10000; k++) {
          var name = tag();
          if (!name) continue;
          pid++;
          base();
          var num = u32(); u32(); u32(); // 番号, 参照, 時刻 (CTime 4 バイト)
          var bname = cstr();
          defs[num] = { name: bname, ents: list() };
        }
      }
    } catch (e) { blockError = e.message; }

    // ブロックを 展開 (入れ子も。同じ 定義の 繰り返しは 8 段まで)
    var flat = [], nBlock = 0, unknownBlock = 0;
    function put(e, M, depth) {
      if (e.t === 'B') {
        var d = defs[e.def];
        if (!d || depth > 8) { unknownBlock++; return; }
        nBlock++;
        var c = Math.cos(e.rot), s = Math.sin(e.rot);
        var m = mul(M, [e.sx * c, e.sx * s, -e.sy * s, e.sy * c, e.x, e.y]);
        d.ents.forEach(function (x) { put(x, m, depth + 1); });
        return;
      }
      flat.push(M ? xform(e, M) : e);
    }
    ents.forEach(function (e) { put(e, null, 0); });
    return { version: version, ents: flat, blocks: nBlock, unknownBlocks: unknownBlock, blockDefs: Object.keys(defs).length, blockError: blockError };
  }

  // 行列 [a, b, c, d, e, f]: (x, y) → (a x + c y + e, b x + d y + f)
  function mul(A, B) {
    if (!A) return B;
    return [A[0] * B[0] + A[2] * B[1], A[1] * B[0] + A[3] * B[1], A[0] * B[2] + A[2] * B[3], A[1] * B[2] + A[3] * B[3],
      A[0] * B[4] + A[2] * B[5] + A[4], A[1] * B[4] + A[3] * B[5] + A[5]];
  }
  function ap(M, x, y) { return [M[0] * x + M[2] * y + M[4], M[1] * x + M[3] * y + M[5]]; }
  function xform(e, M) {
    var o = Object.assign({}, e), q, r;
    var sc = Math.sqrt(Math.abs(M[0] * M[3] - M[1] * M[2])), rot = Math.atan2(M[1], M[0]);
    if (e.t === 'L' || e.t === 'T') {
      q = ap(M, e.x1, e.y1); r = ap(M, e.x2, e.y2);
      o.x1 = q[0]; o.y1 = q[1]; o.x2 = r[0]; o.y2 = r[1];
      if (e.t === 'T') { o.sx = e.sx * sc; o.sy = e.sy * sc; o.ang = e.ang + rot * 180 / Math.PI; }
    } else if (e.t === 'A') {
      q = ap(M, e.cx, e.cy); o.cx = q[0]; o.cy = q[1]; o.r = e.r * sc; o.tilt = e.tilt + rot;
      if (M[0] * M[3] - M[1] * M[2] < 0) { o.a0 = -e.a0 - e.da; } // 鏡 (倍率が 負)
    } else if (e.t === 'S') {
      o.pts = [];
      for (var i = 0; i < 8; i += 2) { q = ap(M, e.pts[i], e.pts[i + 1]); o.pts.push(q[0], q[1]); }
    }
    return o;
  }

  // 円・円弧 → 折れ線の 点 (図面の mm)。PDF も 円を 短い線で 描くので 同じに 比べられる
  function arcPts(e) {
    var full = e.full || Math.abs(Math.abs(e.da) - 2 * Math.PI) < 1e-6;
    var a0 = full ? 0 : e.a0, da = full ? 2 * Math.PI : e.da;
    var n = Math.max(8, Math.min(64, Math.ceil(Math.abs(da) / (2 * Math.PI) * 32)));
    var fl = e.flat || 1, c = Math.cos(e.tilt || 0), s = Math.sin(e.tilt || 0), out = [];
    for (var i = 0; i <= n; i++) {
      var t = a0 + da * i / n, x = e.r * Math.cos(t), y = e.r * fl * Math.sin(t);
      out.push(e.cx + x * c - y * s, e.cy + x * s + y * c);
    }
    return out;
  }

  // 図形 → 線の 束 (anchor.js の collector と 同じ 規則: 図形の 順に 続く 小さい (10pt 未満) 図形を まとめる)。
  // T = 図面の mm → PDF pt の 変換 (x, y) → [X, Y]。draw があれば 確認用の 図に 描く
  function runsOf(doc, T, draw) {
    var runs = [], cur = null, axis = [], walls = []; // walls = 長い 縦・横の 実線 (スリーブの 壁厚)
    function close() { if (cur && cur.seg.length >= 8) runs.push(cur); cur = null; }
    function emit(r, seg) {
      if (!(r[2] - r[0] < 10 && r[3] - r[1] < 10) || !seg.length) { close(); return; }
      if (cur) {
        var bb = cur.bb;
        var u = [Math.min(bb[0], r[0]), Math.min(bb[1], r[1]), Math.max(bb[2], r[2]), Math.max(bb[3], r[3])];
        var near = r[0] <= bb[2] + 1 && r[2] >= bb[0] - 1 && r[1] <= bb[3] + 1 && r[3] >= bb[1] - 1;
        if (near && u[2] - u[0] <= 12 && u[3] - u[1] <= 12) {
          cur.bb = u;
          for (var i = 0; i < seg.length; i++) cur.seg.push(seg[i]);
          return;
        }
        close();
      }
      cur = { bb: r.slice(), seg: seg };
    }
    function poly(pts, closed, fill) { // 図面の mm の 点 → PDF pt の 線
      var P = [], bb = [Infinity, Infinity, -Infinity, -Infinity], seg = [], i;
      for (i = 0; i < pts.length; i += 2) {
        var q = T(pts[i], pts[i + 1]); P.push(q);
        if (q[0] < bb[0]) bb[0] = q[0]; if (q[1] < bb[1]) bb[1] = q[1];
        if (q[0] > bb[2]) bb[2] = q[0]; if (q[1] > bb[3]) bb[3] = q[1];
      }
      for (i = 1; i < P.length; i++) {
        seg.push(P[i - 1][0], P[i - 1][1], P[i][0], P[i][1]);
        var dx = Math.abs(P[i][0] - P[i - 1][0]), dy = Math.abs(P[i][1] - P[i - 1][1]);
        if ((dx < 0.05 && dy > 0.8 && dy < 12) || (dy < 0.05 && dx > 0.8 && dx < 12)) axis.push(P[i - 1][0], P[i - 1][1], P[i][0], P[i][1]);
      }
      if (closed && P.length > 2) seg.push(P[P.length - 1][0], P[P.length - 1][1], P[0][0], P[0][1]);
      if (draw) draw(P, closed, fill, bb);
      emit(bb, seg);
    }
    // 塗りつぶしの 丸 (●) を 同じ 中心の 円 (同じ 間隔) で 描く 図面 (459371.jww: 0.1/0.3/0.5/0.7mm)。
    // 内側の 円が 足りない 組 (0.3/0.5/0.7mm、印刷では ● なのに ⊗ と 見えた) は 同じ 間隔で 内側の 円を 足す
    var rings = {}, extra = new Map();
    doc.ents.forEach(function (e) {
      if (e.t === 'A' && e.full && !e.fill && e.flat === 1) {
        var k = e.cx.toFixed(2) + ',' + e.cy.toFixed(2);
        (rings[k] = rings[k] || []).push(e);
      }
    });
    Object.keys(rings).forEach(function (k) {
      var g = rings[k].slice().sort(function (p, q) { return p.r - q.r; });
      if (g.length < 3) return;
      var d = g[1].r - g[0].r;
      if (!(d > 0)) return;
      for (var i = 2; i < g.length; i++) if (Math.abs(g[i].r - g[i - 1].r - d) > 0.1 * d) return;
      var add = [];
      for (var r = g[0].r - d; r > 0.25 * d; r -= d) add.push(Object.assign({}, g[0], { r: r }));
      if (add.length) extra.set(g[0], add);
    });
    doc.ents.forEach(function (e) {
      if (extra.has(e)) extra.get(e).forEach(function (q) { poly(arcPts(q), false, false); });
      if (e.t === 'L' && (e.style === 1 || e.style === undefined)) { // 実線
        var a = T(e.x1, e.y1), b = T(e.x2, e.y2), dx = Math.abs(b[0] - a[0]), dy = Math.abs(b[1] - a[1]);
        if ((dx < 0.05 && dy >= 15) || (dy < 0.05 && dx >= 15)) walls.push(a[0], a[1], b[0], b[1]);
      }
      if (e.t === 'L') poly([e.x1, e.y1, e.x2, e.y2], false, false);
      else if (e.t === 'A') poly(arcPts(e), !!e.fill, !!e.fill);
      else if (e.t === 'S') poly(e.pts, true, true);
      else if (e.t === 'T') close();
    });
    close();
    runs.axis = axis;
    runs.walls = walls;
    return runs;
  }

  // 文字 → anchor.js の 文字の 項目 (PDF pt、横書きだけ)。凡例・通り芯を 探す
  function textItemsOf(doc, T) {
    var out = [];
    doc.ents.forEach(function (e) {
      if (e.t !== 'T' || !e.s || !String(e.s).trim()) return;
      var a = T(e.x1, e.y1), b = T(e.x2, e.y2);
      var h = T(e.x1 - Math.sin(e.ang * Math.PI / 180) * e.sy, e.y1 + Math.cos(e.ang * Math.PI / 180) * e.sy); // 文字の 上
      var size = Math.hypot(h[0] - a[0], h[1] - a[1]);
      if (!(size > 0) || Math.abs(b[1] - a[1]) > 0.2 * size || b[0] < a[0] || h[1] > a[1]) return; // 横書き (PDF で 左 → 右、上が 上)
      out.push({ t: String(e.s).normalize('NFKC'), x0: a[0], x1: Math.max(b[0], a[0] + 0.5 * size), y0: a[1] - 0.9 * size, y1: a[1] + 0.2 * size, base: a[1], size: size });
    });
    return out;
  }

  // 通り芯の 名前 (X0・Y13 …) と 文字の 中心 (図面の mm)。「X6」「.」「5」と 分かれた 名前は 使わない (1 つだけの 名前)
  function axisLabels(doc) {
    var all = doc.ents.filter(function (e) { return e.t === 'T' && /^[XY]\d+(\.\d+)?$/.test(String(e.s).normalize('NFKC').replace(/\s+/g, '')); });
    var dots = doc.ents.filter(function (e) { return e.t === 'T' && /^[.・]$/.test(String(e.s).trim()); });
    var by = {};
    all.forEach(function (e) {
      var n = String(e.s).normalize('NFKC').replace(/\s+/g, '');
      var c = Math.cos(e.ang * Math.PI / 180), s = Math.sin(e.ang * Math.PI / 180);
      var x = (e.x1 + e.x2) / 2 - s * e.sy / 2, y = (e.y1 + e.y2) / 2 + c * e.sy / 2;
      var dotted = dots.some(function (d) { return Math.hypot(d.x1 - e.x2, d.y1 - e.y2) < 1.5 * e.sy; });
      // 同じ 位置に 重ね書き (459371-スリーブ図.jww は 2 回ずつ) は 1 つ
      if ((by[n] || []).some(function (o) { return Math.hypot(o.x - x, o.y - y) < 0.5; })) return;
      (by[n] = by[n] || []).push({ x: x, y: y, dotted: dotted });
    });
    var out = {};
    Object.keys(by).forEach(function (n) {
      var xs = by[n].filter(function (o) { return !o.dotted; });
      if (xs.length === 1) out[n] = xs[0];
    });
    return out;
  }

  // 1 つの JWW に 図面が 何枚も ある (459371.jww = アンカー伏図 と 杭伏図 が 同じ 通り芯で 並ぶ) → 同じ 名前が 2 回 以上。
  // 通り芯の 文字を 位置で 図面ごとに 分けて (近い 文字を つなぐ。つなぐ 距離を 変えて 何通りも)、
  // 図面ごとの 名前 → 中心 を 返す (中で 1 つだけの 名前。X 2 つ・Y 2 つ 以上 ある 組だけ)。最初は 全体 (axisLabels と 同じ)
  function axisLabelGroups(doc) {
    var all = doc.ents.filter(function (e) { return e.t === 'T' && /^[XY]\d+(\.\d+)?$/.test(String(e.s).normalize('NFKC').replace(/\s+/g, '')); });
    var dots = doc.ents.filter(function (e) { return e.t === 'T' && /^[.・]$/.test(String(e.s).trim()); });
    var L = [];
    all.forEach(function (e) {
      var c = Math.cos(e.ang * Math.PI / 180), s = Math.sin(e.ang * Math.PI / 180);
      if (dots.some(function (d) { return Math.hypot(d.x1 - e.x2, d.y1 - e.y2) < 1.5 * e.sy; })) return;
      var o = { n: String(e.s).normalize('NFKC').replace(/\s+/g, ''), x: (e.x1 + e.x2) / 2 - s * e.sy / 2, y: (e.y1 + e.y2) / 2 + c * e.sy / 2 };
      // 同じ 位置に 重ね書き は 1 つ
      if (L.some(function (q) { return q.n === o.n && Math.hypot(q.x - o.x, q.y - o.y) < 0.5; })) return;
      L.push(o);
    });
    function labelsOf(ids) {
      var by = {};
      ids.forEach(function (i) { (by[L[i].n] = by[L[i].n] || []).push(L[i]); });
      var out = {}, nx = 0, ny = 0;
      Object.keys(by).forEach(function (n) {
        if (by[n].length !== 1) return;
        out[n] = { x: by[n][0].x, y: by[n][0].y };
        if (n[0] === 'X') nx++; else ny++;
      });
      return nx >= 2 && ny >= 2 ? out : null;
    }
    var groups = [], seen = {};
    function add(ids) {
      var k = ids.slice().sort(function (a, b) { return a - b; }).join(',');
      if (seen[k]) return;
      seen[k] = 1;
      var g = labelsOf(ids);
      if (g) groups.push(g);
    }
    add(L.map(function (_, i) { return i; }));
    if (L.length > 2000) return groups;
    [10, 20, 40, 80, 160, 320, 640, 1280].forEach(function (d) {
      // 近い (d mm 以内) 文字を つなぐ
      var p = L.map(function (_, i) { return i; });
      function root(i) { while (p[i] !== i) i = p[i] = p[p[i]]; return i; }
      for (var i = 0; i < L.length; i++) for (var j = i + 1; j < L.length; j++) {
        if (Math.hypot(L[i].x - L[j].x, L[i].y - L[j].y) <= d) p[root(i)] = root(j);
      }
      var cl = {};
      L.forEach(function (_, i) { (cl[root(i)] = cl[root(i)] || []).push(i); });
      Object.keys(cl).forEach(function (k) { add(cl[k]); });
    });
    return groups;
  }

  var api = { parse: parse, runsOf: runsOf, textItemsOf: textItemsOf, axisLabels: axisLabels, axisLabelGroups: axisLabelGroups, arcPts: arcPts };
  if (typeof module === 'object' && module.exports) module.exports = api;
  root.aiwaJww = api;
})(typeof window !== 'undefined' ? window : this);
