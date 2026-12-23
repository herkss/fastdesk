// DXF の 図面を 読む: アンカー算出 (anchor.js) で JWW と 同じく PDF と 同じ 図面を 数えて 比べる (2026-12-07 利用者の要望)。
// 返す 形は jww.js の parse と 同じ ({ ents: [L 線・A 円/円弧・T 文字・S 塗り] }、座標は 図面の 単位、y は 上向き)。
// ブロック (INSERT・寸法の *D ブロック) は 展開して 返す。ASCII DXF だけ (バイナリ DXF は 読めない)。
//   LINE・CIRCLE・ARC・ELLIPSE・LWPOLYLINE・POLYLINE (ふくらみ = 円弧、幅の ある 2 点の 閉じた 円弧 = ドーナツ ●)・SPLINE (点を 結ぶ)・
//   SOLID・TRACE・HATCH (塗りつぶし だけ)・TEXT・MTEXT・ATTRIB・INSERT (配列も)・DIMENSION
// 文字の 長さは DXF に 無いので 文字数から 見積もる (全角 = 高さ、半角 = 高さ の 半分、× 幅係数)
(function (root) {
  'use strict';

  function decoder(name, fatal) {
    try { return new TextDecoder(name, { fatal: !!fatal }); } catch (e) { return null; }
  }
  var U8 = decoder('utf-8', true), SJ = decoder('shift_jis') || decoder('utf-8');
  var D = Math.PI / 180;

  function text(bytes) {
    var b = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    if (String.fromCharCode.apply(null, b.subarray(0, 18)) === 'AutoCAD Binary DXF') {
      throw new Error('バイナリ DXF は 読めません (CAD で ASCII の DXF として 保存してください)');
    }
    // AutoCAD 2007 以降 (AC1021〜) は UTF-8、それより 前・Jw_cad は Shift_JIS (ANSI_932)
    try { return U8.decode(b); } catch (e) { return SJ.decode(b); }
  }

  // 文字の 中の 制御: %%c = φ (直径)、%%d = °、%%p = ±、%%u・%%o = 下線・上線 (消す)、\U+XXXX
  function plain(s) {
    return String(s)
      .replace(/\\U\+([0-9A-Fa-f]{4})/g, function (_, h) { return String.fromCharCode(parseInt(h, 16)); })
      .replace(/%%[cC]/g, 'φ').replace(/%%[dD]/g, '°').replace(/%%[pP]/g, '±').replace(/%%[uUoOkK]/g, '')
      .replace(/%%(\d{3})/g, function (_, n) { return String.fromCharCode(+n); });
  }
  // MTEXT の 書式を 外す → 行の 配列
  function mtextLines(s) {
    s = String(s)
      .replace(/\\\\/g, '\u0001').replace(/\\[{]/g, '\u0002').replace(/\\[}]/g, '\u0003')
      .replace(/\\P/g, '\n').replace(/\\~/g, ' ')
      .replace(/\\S([^;]*?)[\^#/]([^;]*?);/g, '$1/$2')
      .replace(/\\[ACcFfHhQqTtWwp][^;]*;/g, '').replace(/\\[LlOoKkNX]/g, '')
      .replace(/[{}]/g, '')
      .replace(/\u0001/g, '\\').replace(/\u0002/g, '{').replace(/\u0003/g, '}');
    return plain(s).split('\n');
  }
  // 文字列の 長さ (高さ 1 の 時): 全角 1、半角カナ・英数 0.5
  function textLen(s) {
    var n = 0;
    for (var i = 0; i < s.length; i++) {
      var c = s.charCodeAt(i);
      n += c < 0x2000 || (c >= 0xff61 && c <= 0xff9f) ? 0.5 : 1;
    }
    return n;
  }

  function parse(bytes) {
    var src = text(bytes).split(/\r\n|\r|\n/);
    // グループコード と 値の 組
    var P = [];
    for (var i = 0; i + 1 < src.length; i += 2) {
      var code = parseInt(src[i], 10);
      if (isNaN(code)) {
        if (!src[i].trim()) { i--; continue; } // 余分な 空行
        throw new Error('DXF の 形式では ありません (' + (i + 1) + ' 行目)');
      }
      P.push([code, src[i + 1]]);
    }
    if (!P.some(function (p) { return p[0] === 0 && p[1].trim() === 'SECTION'; })) throw new Error('DXF の ファイルでは ありません');

    // 図形 (0 で 始まる まとまり) に 分ける。どの セクションの 中かも
    var recs = [], sect = null, cur = null;
    for (var k = 0; k < P.length; k++) {
      var c = P[k][0], v = P[k][1].trim();
      if (c === 0) {
        if (v === 'SECTION') { sect = null; cur = null; continue; }
        if (v === 'ENDSEC') { sect = null; cur = null; continue; }
        if (v === 'EOF') break;
        cur = { type: v, sect: sect, g: [] };
        recs.push(cur);
        continue;
      }
      if (c === 2 && !cur && sect === null) { sect = v; continue; }
      if (cur) cur.g.push([c, P[k][1]]);
    }

    var version = '';
    var codepage = '';
    for (k = 0; k < P.length - 1; k++) {
      if (P[k][0] === 9 && P[k][1].trim() === '$ACADVER') version = P[k + 1][1].trim();
      if (P[k][0] === 9 && P[k][1].trim() === '$DWGCODEPAGE') codepage = P[k + 1][1].trim();
    }

    // 画層の 線種 (実線 = CONTINUOUS)
    var layerLt = {};
    recs.forEach(function (r) {
      if (r.sect !== 'TABLES' || r.type !== 'LAYER') return;
      layerLt[first(r.g, 2, '')] = first(r.g, 6, 'CONTINUOUS');
    });

    // ブロックの 定義 と モデル空間の 図形
    var defs = {}, model = [], paper = [], blk = null, poly = null, attrsOf = null;
    recs.forEach(function (r) {
      if (r.sect === 'BLOCKS') {
        if (r.type === 'BLOCK') { blk = { name: first(r.g, 2, ''), bx: num(r.g, 10, 0), by: num(r.g, 20, 0), ents: [] }; defs[blk.name] = blk; return; }
        if (r.type === 'ENDBLK') { blk = null; return; }
        if (blk) put(r, blk.ents);
      } else if (r.sect === 'ENTITIES') {
        put(r, num(r.g, 67, 0) === 1 ? paper : model);
      }
    });
    function put(r, list) {
      // POLYLINE → VERTEX … SEQEND、INSERT (属性 あり) → ATTRIB … SEQEND
      if (r.type === 'VERTEX' && poly) { poly.verts.push(r); return; }
      if (r.type === 'ATTRIB' && attrsOf) { attrsOf.attribs.push(r); return; }
      if (r.type === 'SEQEND') { poly = null; attrsOf = null; return; }
      poly = null; attrsOf = null;
      if (r.type === 'POLYLINE') { r.verts = []; poly = r; }
      if (r.type === 'INSERT' && num(r.g, 66, 0) === 1) { r.attribs = []; attrsOf = r; }
      list.push(r);
    }

    // 図形 → jww.js と 同じ 項目 (行列 M = ブロックの 変換)
    var out = [], nBlock = 0, unknownBlock = 0;
    function lt(r) {
      var t = first(r.g, 6, 'BYLAYER');
      if (/^BYLAYER$/i.test(t)) t = layerLt[first(r.g, 8, '0')] || 'CONTINUOUS';
      if (/^BYBLOCK$/i.test(t)) t = 'CONTINUOUS';
      return /^CONTINUOUS$/i.test(t) ? 1 : 2; // jww.js: 1 = 実線
    }
    function emit(e, M) { out.push(M ? xform(e, M) : e); }
    function line(x1, y1, x2, y2, style, M) { emit({ t: 'L', style: style, x1: x1, y1: y1, x2: x2, y2: y2 }, M); }
    // OCS の 押し出しが 下向き (210/220/230 = 0, 0, −1): x を 反転
    function flip(r) { return num(r.g, 230, 1) < 0; }
    function arc(cx, cy, rad, a0, da, style, M, fill) {
      emit({ t: 'A', style: style, cx: cx, cy: cy, r: rad, a0: a0, da: da, tilt: 0, flat: 1, full: Math.abs(Math.abs(da) - 2 * Math.PI) < 1e-6, fill: !!fill }, M);
    }
    // 折れ線 (ふくらみ = 円弧)。width = 幅 (ドーナツ)
    function polyline(pts, bulges, closed, style, M, width) {
      var n = pts.length;
      if (n < 2) return;
      // ドーナツ (DONUT): 2 点・閉じた・ふくらみ ±1・幅 あり → 塗りつぶしの 円 (内側が 小さい) か 2 重の 円
      if (closed && n === 2 && width > 0 && Math.abs(Math.abs(bulges[0] || 0) - 1) < 1e-6 && Math.abs(Math.abs(bulges[1] || 0) - 1) < 1e-6) {
        var cx = (pts[0][0] + pts[1][0]) / 2, cy = (pts[0][1] + pts[1][1]) / 2;
        var rm = Math.hypot(pts[1][0] - pts[0][0], pts[1][1] - pts[0][1]) / 2, ro = rm + width / 2, ri = rm - width / 2;
        if (ri < 0.3 * ro) arc(cx, cy, ro, 0, 2 * Math.PI, style, M, true);
        else { arc(cx, cy, ro, 0, 2 * Math.PI, style, M); arc(cx, cy, ri, 0, 2 * Math.PI, style, M); }
        return;
      }
      var segs = closed ? n : n - 1;
      for (var i = 0; i < segs; i++) {
        var a = pts[i], b = pts[(i + 1) % n], bu = bulges[i] || 0;
        if (Math.abs(bu) < 1e-9) { line(a[0], a[1], b[0], b[1], style, M); continue; }
        var dx = b[0] - a[0], dy = b[1] - a[1], ch = Math.hypot(dx, dy);
        if (!(ch > 0)) continue;
        // 中心 = 弦の 中点 から 左の 法線へ (ch / 2)(1 − b²) / (2b)
        var off = ch / 2 * (1 - bu * bu) / (2 * bu);
        var cx2 = (a[0] + b[0]) / 2 - dy / ch * off, cy2 = (a[1] + b[1]) / 2 + dx / ch * off;
        var th = 4 * Math.atan(bu);
        arc(cx2, cy2, Math.hypot(a[0] - cx2, a[1] - cy2), Math.atan2(a[1] - cy2, a[0] - cx2), th, style, M);
      }
    }
    // 文字: 基線の 始点・終点、高さ、角度 (度)
    function txt(s, x, y, h, wf, ang, M) {
      s = String(s);
      if (!s.trim() || !(h > 0)) return;
      var L = textLen(s) * h * wf, c = Math.cos(ang * D), sn = Math.sin(ang * D);
      emit({ t: 'T', x1: x, y1: y, x2: x + c * L, y2: y + sn * L, sx: h * wf, sy: h, ang: ang, s: s }, M);
    }
    function textRec(r, M) {
      var s = plain(first(r.g, 1, '')), h = num(r.g, 40, 0), wf = num(r.g, 41, 1) || 1, ang = num(r.g, 50, 0);
      var hj = num(r.g, 72, 0), vj = num(r.g, r.type === 'TEXT' ? 73 : 74, 0);
      var x = num(r.g, 10, 0), y = num(r.g, 20, 0), x2 = num(r.g, 11, x), y2 = num(r.g, 21, y);
      if (flip(r)) { x = -x; x2 = -x2; ang = 180 - ang; }
      if (hj === 3 || hj === 5) { // 両端 揃え・フィット: 始点 → 終点
        var L = Math.hypot(x2 - x, y2 - y);
        if (L > 0) {
          ang = Math.atan2(y2 - y, x2 - x) / D;
          wf = L / (textLen(s) * h);
        }
      } else if (hj || vj) {
        var Lw = textLen(s) * h * wf, c = Math.cos(ang * D), sn = Math.sin(ang * D);
        var kx = hj === 1 || hj === 4 ? 0.5 : hj === 2 ? 1 : 0, ky = hj === 4 ? 0.5 : vj === 2 ? 0.5 : vj === 3 ? 1 : 0;
        x = x2 - c * Lw * kx + sn * h * ky;
        y = y2 - sn * Lw * kx - c * h * ky;
      }
      txt(s, x, y, h, wf, ang, M);
    }
    function mtext(r, M) {
      var raw = '';
      r.g.forEach(function (p) { if (p[0] === 3) raw += p[1]; });
      raw += first(r.g, 1, '');
      var lines = mtextLines(raw), h = num(r.g, 40, 0), at = num(r.g, 71, 1) || 1;
      var x = num(r.g, 10, 0), y = num(r.g, 20, 0), ang = num(r.g, 50, 0);
      if (has(r.g, 11)) ang = Math.atan2(num(r.g, 21, 0), num(r.g, 11, 1)) / D;
      if (flip(r)) { x = -x; ang = 180 - ang; }
      var pitch = h * 5 / 3 * (num(r.g, 44, 1) || 1), n = lines.length;
      var c = Math.cos(ang * D), sn = Math.sin(ang * D);
      var row = Math.floor((at - 1) / 3), col = (at - 1) % 3; // 0 上・1 中・2 下 / 0 左・1 中・2 右
      // 1 行目の 基線 (上端から 高さ 分 下)
      var down = row === 0 ? h : row === 1 ? h - ((n - 1) * pitch + h) / 2 : h - ((n - 1) * pitch + h);
      lines.forEach(function (s, i) {
        var L = textLen(s) * h, d = down + i * pitch, back = col * 0.5 * L;
        txt(s, x + sn * d - c * back, y - c * d - sn * back, h, 1, ang, M);
      });
    }
    function hatch(r, M) {
      if (num(r.g, 70, 0) !== 1) return; // 塗りつぶし だけ
      var g = r.g, i = 0, style = 1;
      while (i < g.length && g[i][0] !== 91) i++;
      if (i >= g.length) return;
      var paths = +g[i++][1];
      for (var p = 0; p < paths && i < g.length; p++) {
        while (i < g.length && g[i][0] !== 92) i++;
        if (i >= g.length) break;
        var flags = +g[i++][1], pts = [], circle = null;
        if (flags & 2) { // 折れ線
          var hasB = 0, nv = 0;
          while (i < g.length && g[i][0] !== 93) { if (g[i][0] === 72) hasB = +g[i][1]; i++; }
          nv = +g[i++][1];
          var bul = [];
          for (var v = 0; v < nv && i < g.length; v++) {
            while (i < g.length && g[i][0] !== 10) i++;
            var px = +g[i++][1], py = +g[i++][1], bu = 0;
            if (hasB && i < g.length && g[i][0] === 42) bu = +g[i++][1];
            pts.push([px, py]); bul.push(bu);
          }
          if (nv === 2 && Math.abs(Math.abs(bul[0]) - 1) < 1e-6 && Math.abs(Math.abs(bul[1]) - 1) < 1e-6) {
            circle = [(pts[0][0] + pts[1][0]) / 2, (pts[0][1] + pts[1][1]) / 2, Math.hypot(pts[1][0] - pts[0][0], pts[1][1] - pts[0][1]) / 2];
          } else if (bul.some(function (x) { return x; })) {
            // ふくらみの ある 辺は 点を 足す
            var q = [];
            for (var s = 0; s < pts.length; s++) {
              q.push(pts[s]);
              var bb = bul[s];
              if (!bb) continue;
              var a = pts[s], b = pts[(s + 1) % pts.length], dx = b[0] - a[0], dy = b[1] - a[1], ch = Math.hypot(dx, dy);
              if (!(ch > 0)) continue;
              var off = ch / 2 * (1 - bb * bb) / (2 * bb), cx = (a[0] + b[0]) / 2 - dy / ch * off, cy = (a[1] + b[1]) / 2 + dx / ch * off;
              var a0 = Math.atan2(a[1] - cy, a[0] - cx), th = 4 * Math.atan(bb), rr = Math.hypot(a[0] - cx, a[1] - cy);
              for (var t = 1; t < 8; t++) q.push([cx + rr * Math.cos(a0 + th * t / 8), cy + rr * Math.sin(a0 + th * t / 8)]);
            }
            pts = q;
          }
        } else { // 辺の 並び
          while (i < g.length && g[i][0] !== 93) i++;
          var ne = +g[i++][1];
          for (var e = 0; e < ne && i < g.length; e++) {
            while (i < g.length && g[i][0] !== 72) i++;
            var et = +g[i++][1];
            var f = {};
            // 次の 辺 (72) か 辺の 終わり (97 = 元の 図形の 数) まで
            while (i < g.length && g[i][0] !== 72 && g[i][0] !== 97 && g[i][0] !== 92) {
              if (!(g[i][0] in f)) f[g[i][0]] = +g[i][1];
              else if (et === 4 && (g[i][0] === 10 || g[i][0] === 20)) (f['p' + g[i][0]] = f['p' + g[i][0]] || [f[g[i][0]]]).push(+g[i][1]);
              i++;
            }
            if (et === 1) { pts.push([f[10], f[20]]); }
            else if (et === 2 || et === 3) {
              var cx3 = f[10], cy3 = f[20], ccw = f[73] !== 0;
              var R = et === 2 ? f[40] : Math.hypot(f[11], f[21]), ratio = et === 3 ? f[40] : 1, tilt = et === 3 ? Math.atan2(f[21], f[11]) : 0;
              var s0 = (f[50] || 0) * D, s1 = (f[51] || 0) * D;
              if (!ccw) { s0 = -s0; s1 = -s1; }
              var sw = s1 - s0;
              if (ccw && sw <= 0) sw += 2 * Math.PI;
              if (!ccw && sw >= 0) sw -= 2 * Math.PI;
              if (ne === 1 && Math.abs(Math.abs(sw) - 2 * Math.PI) < 1e-3 && ratio === 1) { circle = [cx3, cy3, R]; continue; }
              var nn = Math.max(4, Math.ceil(Math.abs(sw) / (2 * Math.PI) * 32));
              for (var t2 = 0; t2 <= nn; t2++) {
                var an = s0 + sw * t2 / nn, ex = R * Math.cos(an), ey = R * ratio * Math.sin(an);
                pts.push([cx3 + ex * Math.cos(tilt) - ey * Math.sin(tilt), cy3 + ex * Math.sin(tilt) + ey * Math.cos(tilt)]);
              }
            } else if (et === 4) {
              var xs = f.p10 || [f[10]], ys = f.p20 || [f[20]];
              for (var t3 = 0; t3 < xs.length; t3++) pts.push([xs[t3], ys[t3]]);
            }
          }
        }
        if (circle) arc(circle[0], circle[1], circle[2], 0, 2 * Math.PI, style, M, true);
        else if (pts.length >= 3) {
          var flat = [];
          pts.forEach(function (q2) { flat.push(q2[0], q2[1]); });
          emit({ t: 'S', style: style, pts: flat }, M);
        }
      }
    }
    function insert(r, M, depth) {
      var d = defs[first(r.g, 2, '')];
      if (!d || depth > 8) { unknownBlock++; return; }
      nBlock++;
      var sx = num(r.g, 41, 1), sy = num(r.g, 42, 1), rot = num(r.g, 50, 0) * D;
      var x = num(r.g, 10, 0), y = num(r.g, 20, 0);
      var cols = Math.max(1, num(r.g, 70, 1)), rows = Math.max(1, num(r.g, 71, 1)), cs = num(r.g, 44, 0), rs = num(r.g, 45, 0);
      var c = Math.cos(rot), s = Math.sin(rot);
      for (var i = 0; i < cols; i++) for (var j = 0; j < rows; j++) {
        var ox = x + c * i * cs - s * j * rs, oy = y + s * i * cs + c * j * rs;
        var m = [sx * c, sx * s, -sy * s, sy * c, 0, 0];
        m[4] = ox - (m[0] * d.bx + m[2] * d.by); m[5] = oy - (m[1] * d.bx + m[3] * d.by);
        if (flip(r)) m = mul([-1, 0, 0, 1, 0, 0], m);
        var MM = mul(M, m);
        d.ents.forEach(function (e) { ent(e, MM, depth + 1); });
      }
      (r.attribs || []).forEach(function (a) { if (!(num(a.g, 70, 0) & 1)) textRec(a, M); }); // 属性は WCS
    }
    function ent(r, M, depth) {
      var st = lt(r), x, y;
      switch (r.type) {
        case 'LINE':
          line(num(r.g, 10, 0), num(r.g, 20, 0), num(r.g, 11, 0), num(r.g, 21, 0), st, M);
          break;
        case 'CIRCLE':
          x = num(r.g, 10, 0); if (flip(r)) x = -x;
          arc(x, num(r.g, 20, 0), num(r.g, 40, 0), 0, 2 * Math.PI, st, M);
          break;
        case 'ARC': {
          var a0 = num(r.g, 50, 0), a1 = num(r.g, 51, 0);
          x = num(r.g, 10, 0);
          if (flip(r)) { x = -x; var t = a0; a0 = 180 - a1; a1 = 180 - t; }
          var da = a1 - a0;
          while (da <= 0) da += 360;
          arc(x, num(r.g, 20, 0), num(r.g, 40, 0), a0 * D, da * D, st, M);
          break;
        }
        case 'ELLIPSE': {
          var mx = num(r.g, 11, 1), my = num(r.g, 21, 0), R = Math.hypot(mx, my), p0 = num(r.g, 41, 0), p1 = num(r.g, 42, 2 * Math.PI);
          var dp = p1 - p0;
          while (dp <= 0) dp += 2 * Math.PI;
          emit({ t: 'A', style: st, cx: num(r.g, 10, 0), cy: num(r.g, 20, 0), r: R, a0: p0, da: dp, tilt: Math.atan2(my, mx), flat: num(r.g, 40, 1), full: Math.abs(dp - 2 * Math.PI) < 1e-6 }, M);
          break;
        }
        case 'LWPOLYLINE': {
          var pts = [], bul = [], g = r.g;
          for (var i = 0; i < g.length; i++) {
            if (g[i][0] === 10) { pts.push([+g[i][1], 0]); bul.push(0); }
            else if (g[i][0] === 20 && pts.length) pts[pts.length - 1][1] = +g[i][1];
            else if (g[i][0] === 42 && pts.length) bul[bul.length - 1] = +g[i][1];
          }
          if (flip(r)) { pts.forEach(function (p) { p[0] = -p[0]; }); bul = bul.map(function (b) { return -b; }); }
          polyline(pts, bul, (num(r.g, 70, 0) & 1) === 1, st, M, num(r.g, 43, 0) || num(r.g, 40, 0));
          break;
        }
        case 'POLYLINE': {
          var fl = num(r.g, 70, 0);
          if (fl & (16 | 64)) break; // 3D メッシュ・ポリフェース
          var vp = [], vb = [];
          r.verts.forEach(function (v) {
            if (num(v.g, 70, 0) & 16) return; // スプラインの 制御点
            vp.push([num(v.g, 10, 0), num(v.g, 20, 0)]); vb.push(num(v.g, 42, 0));
          });
          if (flip(r)) { vp.forEach(function (p) { p[0] = -p[0]; }); vb = vb.map(function (b) { return -b; }); }
          polyline(vp, vb, (fl & 1) === 1, st, M, num(r.g, 40, 0));
          break;
        }
        case 'SPLINE': {
          var fx = all(r.g, 11), fy = all(r.g, 21), cx = all(r.g, 10), cy = all(r.g, 20);
          var px = fx.length >= 2 ? fx : cx, py = fx.length >= 2 ? fy : cy, sp = [];
          for (var k2 = 0; k2 < px.length; k2++) sp.push([px[k2], py[k2]]);
          polyline(sp, [], (num(r.g, 70, 0) & 1) === 1, st, M, 0);
          break;
        }
        case 'SOLID':
        case 'TRACE': {
          var q = [10, 11, 13, 12].map(function (c) { return [num(r.g, c, 0), num(r.g, c + 10, 0)]; }); // 1 → 2 → 4 → 3 の 順に 回る
          if (flip(r)) q.forEach(function (p) { p[0] = -p[0]; });
          emit({ t: 'S', style: st, pts: [q[0][0], q[0][1], q[1][0], q[1][1], q[2][0], q[2][1], q[3][0], q[3][1]] }, M);
          break;
        }
        case 'HATCH':
          hatch(r, M);
          break;
        case 'TEXT':
        case 'ATTRIB':
          textRec(r, M);
          break;
        case 'MTEXT':
          mtext(r, M);
          break;
        case 'INSERT':
          insert(r, M, depth);
          break;
        case 'DIMENSION': { // 寸法の 図 = 名前の ない ブロック (*D…) を そのまま
          var d = defs[first(r.g, 2, '')];
          if (d) { nBlock++; d.ents.forEach(function (e) { ent(e, M, depth + 1); }); }
          break;
        }
      }
    }
    // モデル空間 (無ければ ペーパー空間)
    var top = model.length ? model : paper;
    top.forEach(function (r) { ent(r, null, 0); });
    return {
      version: 'DXF ' + version + (codepage ? ' ' + codepage : ''), format: 'dxf', ents: out,
      blocks: nBlock, unknownBlocks: unknownBlock, blockDefs: Object.keys(defs).filter(function (n) { return n[0] !== '*'; }).length, blockError: null,
    };
  }

  function first(g, code, def) { for (var i = 0; i < g.length; i++) if (g[i][0] === code) return String(g[i][1]).trim(); return def; }
  function has(g, code) { for (var i = 0; i < g.length; i++) if (g[i][0] === code) return true; return false; }
  function num(g, code, def) { var v = first(g, code, null); if (v === null) return def; var n = parseFloat(v); return isNaN(n) ? def : n; }
  function all(g, code) { var o = []; for (var i = 0; i < g.length; i++) if (g[i][0] === code) o.push(+g[i][1]); return o; }

  // 行列 [a, b, c, d, e, f]: (x, y) → (a x + c y + e, b x + d y + f)  (jww.js と 同じ)
  function mul(A, B) {
    if (!A) return B;
    return [A[0] * B[0] + A[2] * B[1], A[1] * B[0] + A[3] * B[1], A[0] * B[2] + A[2] * B[3], A[1] * B[2] + A[3] * B[3],
      A[0] * B[4] + A[2] * B[5] + A[4], A[1] * B[4] + A[3] * B[5] + A[5]];
  }
  function ap(M, x, y) { return [M[0] * x + M[2] * y + M[4], M[1] * x + M[3] * y + M[5]]; }
  function xform(e, M) {
    var o = Object.assign({}, e), q, r;
    var det = M[0] * M[3] - M[1] * M[2], sc = Math.sqrt(Math.abs(det)), rot = Math.atan2(M[1], M[0]);
    if (e.t === 'L' || e.t === 'T') {
      q = ap(M, e.x1, e.y1); r = ap(M, e.x2, e.y2);
      o.x1 = q[0]; o.y1 = q[1]; o.x2 = r[0]; o.y2 = r[1];
      if (e.t === 'T') { o.sx = e.sx * sc; o.sy = e.sy * sc; o.ang = Math.atan2(r[1] - q[1], r[0] - q[0]) / D || e.ang + rot / D; }
    } else if (e.t === 'A') {
      q = ap(M, e.cx, e.cy); o.cx = q[0]; o.cy = q[1];
      // 縦横の 倍率が 違う → 楕円 (円・円弧 だけ)
      var ax = Math.hypot(M[0], M[1]), ay = Math.hypot(M[2], M[3]);
      if (Math.abs(ax - ay) > 1e-9 * Math.max(ax, ay) && (e.flat || 1) === 1 && !(e.tilt)) { o.r = e.r * ax; o.flat = ay / ax; }
      else o.r = e.r * sc;
      o.tilt = (e.tilt || 0) + rot;
      if (det < 0) o.a0 = -e.a0 - e.da; // 鏡
    } else if (e.t === 'S') {
      o.pts = [];
      for (var i = 0; i < e.pts.length; i += 2) { q = ap(M, e.pts[i], e.pts[i + 1]); o.pts.push(q[0], q[1]); }
    }
    return o;
  }

  var api = { parse: parse, isDxf: function (bytes) {
    var b = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    var head = String.fromCharCode.apply(null, b.subarray(0, Math.min(b.length, 2048)));
    return /^AutoCAD Binary DXF/.test(head) || /(^|\n)\s*0\s*\r?\n\s*SECTION/.test(head);
  } };
  if (typeof module === 'object' && module.exports) module.exports = api;
  root.aiwaDxf = api;
})(typeof window !== 'undefined' ? window : this);
