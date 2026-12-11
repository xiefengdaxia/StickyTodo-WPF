function collect() {
  var base = 'https://artificialanalysis.ai/zh/leaderboards/models';
  var uas = [
    'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/152.0.0.0 Safari/537.36',
    'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/151.0.0.0 Safari/537.36',
    'Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:144.0) Gecko/20100101 Firefox/144.0'
  ];
  var html = '', last = null;
  // CDN 偶发 TLS EOF；多试几次，每次由底层再自动换新连接重试一次
  for (var i = 0; i < 6; i++) {
    var url = base + (i === 0 ? '' : '?retry=' + i);
    try {
      var r = http(url, {
        method: 'GET',
        headers: {
          'User-Agent': uas[i % uas.length],
          'Accept': 'text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8',
          'Accept-Language': 'zh-CN,zh;q=0.9,en;q=0.8'
        },
        timeout_ms: 20000
      });
      last = r;
      if (r && r.ok && r.body && r.body.length > 20000) { html = r.body; break; }
    } catch (e) { last = { status: 0, body: '' }; }
  }
  if (!html) throw new Error('抓取排行榜失败：HTTP ' + (last ? last.status : 0));

  var data = parseModels(html);
  if (!data.length) throw new Error('未解析出模型数据，页面结构可能已变化');

  // 按智能指数从高到低排；没有分数的排后面（按名字）
  data.sort(function (a, b) {
    var x = a.intelligence === null ? -1 : a.intelligence;
    var y = b.intelligence === null ? -1 : b.intelligence;
    if (y !== x) return y - x;
    return a.model < b.model ? -1 : (a.model > b.model ? 1 : 0);
  });

  var out = [];
  var scored = 0;
  for (var j = 0; j < data.length; j++) {
    var d = data[j];
    if (d.intelligence !== null) { scored++; }
    out.push({
      rank: j + 1,
      model: d.model,
      variant: d.variant,
      company: d.company,
      intelligence: d.intelligence,
      cost: d.cost,
      time: d.time,
      latency: d.latency,
      context: d.context,
      deprecated: d.deprecated,
      openWeights: d.openWeights
    });
  }

  return { models: out, total: out.length, scored: scored, source: base };
}

// 页面里 Next.js 把整张排行榜塞在 initialModels 属性里（当前 298 条，含 161 条
// 没有智能分的模型）。直接解析这段 JSON，比解析 <tr> 更全也更稳。
// Jint 沙盒有语句数上限，所以用单趟字符扫描（跳过转义）找数组收尾。
function parseModels(html) {
  var i = html.indexOf('initialModels');
  if (i < 0) return parseTables(html);
  var start = html.indexOf('[', i);
  if (start < 0) return parseTables(html);

  var BS = String.fromCharCode(92);
  var depth = 0, end = -1;
  for (var k = start; k < html.length; k++) {
    var ch = html.charAt(k);
    if (ch === BS) { k++; continue; }
    if (ch === '[') { depth++; }
    else if (ch === ']') { depth--; if (depth === 0) { end = k + 1; break; } }
  }
  if (end < 0) return parseTables(html);

  var text = decode(html.substring(start, end));
  var arr;
  try { arr = JSON.parse(text); } catch (e) { return parseTables(html); }
  return normalize(arr);
}

// Next.js 块级转义：\\" 是字符串内的合法转义（保留），\" 是块级（还原成 "）
function decode(raw) {
  var QUOTE = String.fromCharCode(34);
  var BS = String.fromCharCode(92);
  return raw
    .split(BS + BS + QUOTE).join(String.fromCharCode(1))
    .split(BS + QUOTE).join(QUOTE)
    .split(String.fromCharCode(1)).join(BS + QUOTE);
}

function normalize(arr) {
  var out = [];
  if (!arr || !arr.length) return out;

  for (var i = 0; i < arr.length; i++) {
    var x = arr[i];
    if (!x || !x.name) continue;
    out.push({
      model: (x.release && x.release.name) ? x.release.name : x.name,
      variant: x.suffix || '',
      company: x.modelCreatorName || '',
      intelligence: round(numOrNull(x.intelligenceIndex), 1),
      cost: numOrNull(x.intelligenceIndexCostPerTask),
      time: numOrNull(x.intelligenceIndexTimePerTask) === null ? null : Math.round(x.intelligenceIndexTimePerTask / 6) / 10,
      latency: round(numOrNull(x.timeToFirstToken), 2),
      context: fmtContext(x.contextWindowTokens),
      deprecated: !!x.deprecated,
      openWeights: !!x.isOpenWeights
    });
  }

  return out;
}

// 兜底：页面结构变了就退回解析表格（只有带智能分的行）
function parseTables(html) {
  var out = [];
  var pos = 0;
  while (true) {
    var s = html.indexOf('<tr', pos);
    if (s < 0) break;
    var e = html.indexOf('</tr>', s);
    if (e < 0) break;
    pos = e + 6;

    var cells = extractCells(html.substring(s, e));
    if (cells.length < 6) continue;
    var intel = numOrNull(cells[1]);
    if (intel === null) continue;
    out.push({
      model: cells[0], variant: '', company: '', intelligence: intel,
      cost: numOrNull(cells[2]), time: numOrNull(cells[3]),
      latency: numOrNull(cells[4]), context: cells[5],
      deprecated: false, openWeights: false
    });
  }

  return out;
}

// 取一行的 <td> 纯文本（按位置扫描，不用正则）
function extractCells(row) {
  var cells = [];
  var pos = 0;
  while (true) {
    var s = row.indexOf('<td', pos);
    if (s < 0) break;
    var gt = row.indexOf('>', s);
    if (gt < 0) break;
    var e = row.indexOf('</td>', gt);
    if (e < 0) break;
    cells.push(strip(row.substring(gt + 1, e)));
    pos = e + 5;
  }

  return cells;
}

function strip(s) {
  var out = '';
  var inTag = false;
  for (var i = 0; i < s.length; i++) {
    var ch = s.charAt(i);
    if (ch === '<') { inTag = true; continue; }
    if (ch === '>') { inTag = false; continue; }
    if (!inTag) out += ch;
  }

  out = out.split('&amp;').join('&').split('&lt;').join('<').split('&gt;').join('>')
    .split('&quot;').join('"').split('&#x27;').join("'").split('&#39;').join("'");
  return out.split(String.fromCharCode(10)).join(' ').split(String.fromCharCode(9)).join(' ').trim();
}

function numOrNull(v) {
  if (v === null || v === undefined) return null;
  var n = typeof v === 'number' ? v : parseFloat(String(v).replace(/[$,%]/g, ''));
  return isNaN(n) ? null : n;
}

function round(v, digits) {
  if (v === null) return null;
  var f = Math.pow(10, digits);
  return Math.round(v * f) / f;
}

function fmtContext(tokens) {
  var n = numOrNull(tokens);
  if (n === null || n <= 0) return '—';
  if (n >= 1000000) return (Math.round(n / 100000) / 10) + 'M';
  if (n >= 1000) return Math.round(n / 1000) + 'k';
  return String(n);
}