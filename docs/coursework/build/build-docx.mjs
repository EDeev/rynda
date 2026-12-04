// Сборка пояснительной записки курсового проекта Rynda в .docx.
//
// Источник — Markdown в ../report/ (по файлу на часть) и ../report/meta.json (титул и задание). Правим только их,
// .docx — результат: руками его не править, следующая сборка затрёт. Правила оформления — ../formatting.md
// (методичка ФИТ, ГОСТ 7.32-2017). Запуск: npm install && npm run build (из этой папки); --strict — код возврата 1,
// если есть замечания или незаполненные заготовки [[…]] (для финальной сборки перед сдачей).
//
// Разметка в Markdown (сверх обычной) — подробно в ../README.md, «Как писать черновик»:
//   # ВВЕДЕНИЕ                — структурный элемент: по центру, прописными, с новой страницы
//   # 1 Анализ …              — раздел (номер в начале): с абзаца, жирным, с новой страницы
//   ## 1.1 …                  — подраздел
//   # ПРИЛОЖЕНИЕ А + ## Название — приложение (название — в заголовке и в содержании)
//   Таблица: Название {#tab:x}  — подпись к таблице сразу под ней (нумеруется сама)
//   ![Название](путь){#fig:x}  — рисунок PNG или JPEG (нет файла — место для рисунка, подсвечено)
//   [@fig:x] [@tab:x]         — номер рисунка / таблицы;  [@src:x] — ссылка на источник «[N]»
//   [[текст]]                 — заготовка, которую надо дописать: в .docx подсвечена жёлтым
//   <!-- … -->                — заметка для себя: в .docx не попадает (в блоках кода — остаётся как код)
//
// Markdown разбирается один раз (parseBlocks); и нумерация, и вывод идут по одним и тем же блокам — номер, который
// подставится в ссылку [@tab:x], всегда совпадает с номером в подписи таблицы.

import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import JSZip from "jszip";
import {
  AlignmentType, BorderStyle, Document, Footer, HeadingLevel, ImageRun, LevelFormat, LineRuleType, Packer,
  PageNumber, Paragraph, Table, TableCell, TableRow, TextRun, VerticalAlign, WidthType,
  TabStopType, LeaderType, Tab,
} from "docx";

const here = path.dirname(fileURLToPath(import.meta.url));
const reportDir = path.resolve(here, "../report");
const outFile = path.resolve(here, "../Rynda-coursework.docx");
const strict = process.argv.includes("--strict");
const metaText = fs.readFileSync(path.join(reportDir, "meta.json"), "utf8");
const meta = JSON.parse(metaText);

// ---- размеры (DXA: 1 мм ≈ 56.7) и шрифты — по методичке ФИТ ----
const MM = 56.7;
const PAGE = { width: Math.round(210 * MM), height: Math.round(297 * MM) };
const MARGIN = { left: Math.round(30 * MM), right: Math.round(15 * MM), top: Math.round(20 * MM), bottom: Math.round(20 * MM) };
const TEXT_WIDTH = PAGE.width - MARGIN.left - MARGIN.right;
const FONT = "Times New Roman";
const CODE_FONT = "Lucida Sans Typewriter";
const SIZE = 28;          // 14 пт (в полупунктах)
const TABLE_SIZE = 24;    // 12 пт — в таблицах можно 12 или 10, один на таблицу
const INDENT = 709;       // абзацный отступ 1,25 см
const LINE = 360;         // интервал 1,5
const PT = 20;            // 1 пт в DXA: 12 пт до заголовка = 240

const warnings = [];
const warn = (w) => { if (!warnings.includes(w)) warnings.push(w); };

// ---- чтение: переводы строк Windows → \n; заметки <!-- --> вырезаются только вне блоков кода ----
function stripComments(md, file) {
  const out = [];
  let seg = [], inCode = false;
  const flushSeg = () => {
    if (!seg.length) return;
    // заметка, занимающая целые строки, уходит вместе с ними (иначе пустая строка разорвала бы абзац или список);
    // заметка внутри строки — только сама
    const s = seg.join("\n").replace(/^[ \t]*<!--[\s\S]*?-->[ \t]*(?:\n|$)/gm, "").replace(/<!--[\s\S]*?-->/g, "");
    if (s.includes("<!--")) warn(`${file}: незакрытый комментарий «<!--» — текст после него попадёт в документ`);
    out.push(s);
    seg = [];
  };
  for (const l of md.split("\n")) {
    if (l.startsWith("```")) { if (!inCode) flushSeg(); inCode = !inCode; out.push(l); continue; }
    (inCode ? out : seg).push(l);
  }
  flushSeg();
  return out.join("\n");
}
const readPart = (f) => stripComments(fs.readFileSync(path.join(reportDir, f), "utf8").replace(/\r\n?/g, "\n"), f);

// ---- разбор строки таблицы: «|» внутри `кода` и «\|» — не разделители ----
function splitRow(line) {
  const cells = [];
  let cur = "", inCode = false;
  const s = line.trim().replace(/^\|/, "").replace(/\|$/, "");
  for (let i = 0; i < s.length; i++) {
    const ch = s[i];
    if (ch === "\\" && s[i + 1] === "|") { cur += "|"; i++; continue; }
    if (ch === "`") inCode = !inCode;
    if (ch === "|" && !inCode) { cells.push(cur.trim()); cur = ""; continue; }
    cur += ch;
  }
  cells.push(cur.trim());
  return cells;
}
const isSeparatorRow = (l) => /^\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$/.test(l.trim());
// метка — всё до «]» или «}», кроме пробелов: опечатка кириллицей ([@src:prоmetheus]) даёт «нет такой метки», а не тишину
const KEY = "[^\\]\\s{}]+";
const CAPTION = new RegExp(`^Таблица:\\s*(.*?)\\s*(?:\\{#(tab:${KEY})\\})?\\s*$`);
const FIGURE = new RegExp(`^!\\[(.*)\\]\\(([^)\\s]+)\\)\\s*(?:\\{#(fig:${KEY})\\})?\\s*$`);
const REF = new RegExp(`\\[@(${KEY})\\]`, "g");
const SRC_ITEM = new RegExp(`^\\{#(src:${KEY})\\}\\s*(.*)$`);

// ---- разбор Markdown одной части в блоки ----
function parseBlocks(md, file) {
  const lines = md.split("\n");
  const blocks = [];
  const isRefs = /references/.test(file);
  let para = [];
  const flush = () => { if (para.length) { blocks.push({ type: "para", text: para.join(" ") }); para = []; } };

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (!line.trim()) { flush(); continue; }
    let m;
    if ((m = line.match(/^#\s+(?:ПРИЛОЖЕНИЕ|Приложение)\s+([А-ЯA-Z])(?=[\s.]|$)\.?\s*(.*?)\s*$/))) {
      flush();
      let title = m[2];
      if (!title) {
        let j = i + 1;
        while (j < lines.length && !lines[j].trim()) j++;
        if (lines[j]?.startsWith("## ")) { title = lines[j].slice(3).trim(); i = j; }
      }
      if (!title) warn(`${file}: у приложения ${m[1]} нет названия (строка «## Название» под заголовком)`);
      blocks.push({ type: "appendix", letter: m[1], title });
      continue;
    }
    if ((m = line.match(/^(#{1,6})\s+(.*)$/))) {
      flush();
      let level = m[1].length;
      if (level > 3) { warn(`${file}: заголовок «${m[2]}» уровня ${level} — в записке только до ###, выведен как ###`); level = 3; }
      blocks.push({ type: "heading", level, title: m[2].trim() });
      continue;
    }
    if (line.startsWith("```")) {
      flush();
      const code = [];
      let closed = false;
      while (++i < lines.length) { if (lines[i].startsWith("```")) { closed = true; break; } code.push(lines[i]); }
      if (!closed) warn(`${file}: незакрытый блок кода \`\`\` — весь остаток файла ушёл в листинг`);
      blocks.push({ type: "code", lines: code });
      continue;
    }
    if (line.startsWith("![")) {
      flush();
      if ((m = line.match(FIGURE))) {
        if (!m[1].trim()) warn(`${file}: у рисунка ${m[2]} нет названия ![Название](…)`);
        blocks.push({ type: "figure", title: m[1].trim() || "[[название рисунка]]", src: m[2], id: m[3] ?? null });
      }
      else { warn(`${file}: строка похожа на рисунок, но не разобрана: ${line}`); para.push(line.trim()); }
      continue;
    }
    if (line.startsWith("|")) {
      flush();
      const raw = [];
      for (; i < lines.length && lines[i].startsWith("|"); i++) raw.push(lines[i]);
      raw.forEach((l, k) => { if (k !== 1 && isSeparatorRow(l)) warn(`${file}: строка-разделитель «${l.trim()}» не под шапкой таблицы — убрана`); });
      const rows = raw.filter((l) => !isSeparatorRow(l)).map(splitRow);
      const cols = rows[0].length;
      rows.forEach((r, k) => {
        if (r.length === cols) return;
        warn(`${file}: в строке ${k + 1} таблицы «${r[0]}» ${r.length} ячеек, а в шапке ${cols}`);
        if (r.length < cols) while (r.length < cols) r.push("");
        else r.splice(cols - 1, r.length, r.slice(cols - 1).join(" | "));
      });
      // подпись — сразу под таблицей (пустая строка между ними допускается)
      let j = i;
      while (j < lines.length && !lines[j].trim() && j - i < 1) j++;
      let caption = null, id = null;
      if ((m = lines[j]?.match(CAPTION))) {
        caption = m[1] || null; id = m[2] ?? null; i = j;
        if (!caption) warn(`${file}: у таблицы «${rows[0].join(" | ").slice(0, 40)}…» пустая подпись`);
      }
      else { i--; warn(`${file}: таблица «${rows[0].join(" | ").slice(0, 40)}…» без подписи «Таблица: …» под ней`); }
      blocks.push({ type: "table", rows, caption, id });
      continue;
    }
    if (CAPTION.test(line)) {
      flush();
      warn(`${file}: подпись «${line}» не под таблицей — выведена обычным абзацем`);
      blocks.push({ type: "para", text: line });
      continue;
    }
    if (/^\s*([-*]|\d+\.)\s+/.test(line)) {
      flush();
      const items = [];
      for (; i < lines.length; i++) {
        const l = lines[i];
        if ((m = l.match(/^\s*([-*]|\d+\.)\s+(.*)$/))) items.push({ ordered: /\d/.test(m[1]), text: m[2] });
        else if (/^\s{2,}\S/.test(l) && items.length) items[items.length - 1].text += " " + l.trim();
        else { i--; break; }
      }
      blocks.push({ type: isRefs ? "refs" : "list", items });
      continue;
    }
    para.push(line.trim());
  }
  flush();
  return blocks;
}

const parts = fs.readdirSync(reportDir).filter((f) => /^\d\d-.*\.md$/.test(f)).sort();
const doc = parts.map((f) => ({ file: f, blocks: parseBlocks(readPart(f), f) }));

// ---- проход 1: номера рисунков, таблиц, приложений; порядок первого упоминания источников; где на что ссылаются ----
const labels = new Map();      // fig:x → «3» или «Б.1», tab:x → «2»
const citeOrder = [];          // ключи src:… в порядке первого упоминания
const defPos = new Map(), firstRefPos = new Map();
const blockTexts = (b) => {
  switch (b.type) {
    case "para": return [b.text];
    case "heading": return [b.title];
    case "appendix": return [b.title];
    case "list": return b.items.map((it) => it.text);
    case "figure": return [b.title];
    case "table": return [b.caption ?? "", ...b.rows.flat()];   // подпись — над таблицей, читается первой
    default: return [];       // code, refs — не упоминания
  }
};
let figCount = 0, tabCount = 0;
{
  let appendix = null, appFig = 0, appTab = 0, pos = 0;
  for (const { blocks } of doc) {
    for (const b of blocks) {
      pos++;
      if (b.type === "appendix") { appendix = b.letter; appFig = 0; appTab = 0; }
      if (b.type === "figure" || b.type === "table") {
        const isFig = b.type === "figure";
        b.number = appendix ? `${appendix}.${isFig ? ++appFig : ++appTab}` : String(isFig ? ++figCount : ++tabCount);
        const what = isFig ? `рисунок ${b.number}` : `таблица ${b.number}`;
        if (b.id) {
          if (labels.has(b.id)) warn(`метка ${b.id} повторяется — ссылки ведут на последний (${what})`);
          labels.set(b.id, b.number); defPos.set(b.id, { pos, what });
        } else warn(`${what} без метки {#…} — на неё нельзя сослаться, а по методичке ссылка обязательна`);
      }
      for (const t of blockTexts(b)) {
        for (const m of t.matchAll(REF)) {
          const key = m[1];
          if (key.startsWith("src:")) { if (!citeOrder.includes(key)) citeOrder.push(key); }
          else if (key !== b.id && !firstRefPos.has(key)) firstRefPos.set(key, pos);   // ссылка из своей же подписи не считается
        }
      }
    }
  }
  for (const [id, { pos, what }] of defPos) {
    if (!firstRefPos.has(id)) warn(`на ${what} (${id}) нет ссылки в тексте`);
    else if (firstRefPos.get(id) > pos) warn(`${what} (${id}) стоит раньше первой ссылки на него — по методичке после`);
  }
}

// ---- источники: список и проверка ключей ----
const refItems = doc.flatMap(({ blocks }) => blocks.filter((b) => b.type === "refs").flatMap((b) => b.items)).map((it) => {
  const m = it.text.match(SRC_ITEM);
  if (!m) warn(`источник без метки {#src:…}: ${it.text.slice(0, 50)}…`);
  return m ? { key: m[1], text: m[2] } : { key: null, text: it.text };
});
const refKeys = refItems.map((r) => r.key).filter(Boolean);
for (const k of refKeys.filter((k, i) => refKeys.indexOf(k) !== i)) warn(`источник ${k} в списке дважды`);
for (const k of citeOrder) if (!refKeys.includes(k)) warn(`ссылка на источник ${k}, которого нет в списке`);
// номера — только у источников, которые реально есть в списке: опечатка в ключе не сдвигает остальные
const citedInList = citeOrder.filter((k) => refKeys.includes(k));

const refText = (key) => {
  if (key.startsWith("src:")) { const i = citedInList.indexOf(key); return i < 0 ? null : `[${i + 1}]`; }
  return labels.get(key) ?? null;
};

// ---- строчная разметка: **жирный**, *курсив*, `код`, [[заготовка]], [@ссылка], [текст](адрес) ----
// в [[…]] допускаются одиночные скобки — «[[см. [@src:x]]]» закрывается на своих «]]»
function inline(text, base = {}) {
  const runs = [];
  const re = /\*\*(.+?)\*\*|\*(.+?)\*|`([^`]+)`|\[\[((?:[^[\]]|\[[^[\]]*\])+?)\]\]|\[@([^\]\s{}]+)\]|\[([^\]]+)\]\(([^)]+)\)/g;
  let last = 0, m;
  const plain = (t) => t && runs.push(new TextRun({ text: t, ...base }));
  while ((m = re.exec(text))) {
    plain(text.slice(last, m.index));
    if (m[1] !== undefined) runs.push(...inline(m[1], { ...base, bold: true }));
    else if (m[2] !== undefined) runs.push(...inline(m[2], { ...base, italics: true }));
    else if (m[3] !== undefined) runs.push(new TextRun({ text: m[3], ...base }));
    else if (m[4] !== undefined) runs.push(...inline(m[4], { ...base, highlight: "yellow" }));
    else if (m[5] !== undefined) {
      const t = refText(m[5]);
      if (t === null) warn(`нет такой метки: ${m[5]}`);
      runs.push(new TextRun({ text: t ?? `[??${m[5]}]`, ...base, ...(t === null ? { highlight: "red" } : {}) }));
    } else {
      warn(`ссылка «${m[6]}» → ${m[7]}: в записке адрес не печатается — дать его текстом или источником`);
      runs.push(...inline(m[6], base));
    }
    last = re.lastIndex;
  }
  plain(text.slice(last));
  return runs;
}

// ---- абзацы ----
const body = (children, extra = {}) => new Paragraph({
  children, alignment: AlignmentType.JUSTIFIED, indent: { firstLine: INDENT }, spacing: { line: LINE, before: 0, after: 0 }, ...extra,
});
const centered = (children, extra = {}) => new Paragraph({ children, alignment: AlignmentType.CENTER, spacing: { line: LINE, before: 0, after: 0 }, ...extra });
const text = (t, o = {}) => new TextRun({ text: t, ...o });
const gap6 = () => new Paragraph({ children: [], spacing: { before: 0, after: 0, line: 6 * PT, lineRule: LineRuleType.EXACT } });

function structuralHeading(title, subtitle = null) {
  return new Paragraph({
    heading: HeadingLevel.HEADING_1, alignment: AlignmentType.CENTER, pageBreakBefore: true, indent: { firstLine: 0 },
    children: [...inline(title.replace(/(\[@[^\]]*\]|`[^`]*`)|([^[`]+)/g, (all, keep, plain) => keep ?? plain.toUpperCase())), ...(subtitle ? [new TextRun({ break: 1 }), ...inline(subtitle, { bold: false })] : [])],
  });
}
function sectionHeading(title, level) {
  return new Paragraph({
    heading: level === 1 ? HeadingLevel.HEADING_1 : level === 2 ? HeadingLevel.HEADING_2 : HeadingLevel.HEADING_3,
    alignment: AlignmentType.JUSTIFIED, pageBreakBefore: level === 1, indent: { firstLine: INDENT }, children: inline(title),
  });
}

// PNG и JPEG: формат — по сигнатуре, размер — из заголовка файла
function imageInfo(buf) {
  if (buf.length > 24 && buf.readUInt32BE(0) === 0x89504e47) return { type: "png", w: buf.readUInt32BE(16), h: buf.readUInt32BE(20) };
  if (buf[0] === 0xff && buf[1] === 0xd8) {
    for (let o = 2; o + 9 < buf.length;) {
      if (buf[o] !== 0xff) { o++; continue; }
      const mk = buf[o + 1];
      if (mk >= 0xc0 && mk <= 0xcf && ![0xc4, 0xc8, 0xcc].includes(mk)) return { type: "jpg", h: buf.readUInt16BE(o + 5), w: buf.readUInt16BE(o + 7) };
      o += 2 + buf.readUInt16BE(o + 2);
    }
  }
  return null;
}

function figure(b) {
  const file = path.resolve(reportDir, b.src);
  const info = fs.existsSync(file) ? imageInfo(fs.readFileSync(file)) : null;
  const out = [];
  if (info) {
    const maxW = 160 * 3.78, maxH = 120 * 3.78;     // пиксели при 96 dpi: до 16 см в ширину и 12 см в высоту
    const k = Math.min(maxW / info.w, maxH / info.h, 1);
    out.push(centered([new ImageRun({ type: info.type, data: fs.readFileSync(file), transformation: { width: Math.round(info.w * k), height: Math.round(info.h * k) } })],
      { spacing: { before: 12 * PT, after: 0, line: 240 }, keepNext: true }));
  } else {
    warn(fs.existsSync(file) ? `рисунок ${b.number}: ${b.src} — не PNG и не JPEG, вставлено место для рисунка` : `нет файла рисунка ${b.number}: ${b.src}`);
    out.push(centered([text(`[место для рисунка: ${b.src}]`, { highlight: "yellow" })], {
      spacing: { before: 12 * PT, after: 0, line: LINE }, keepNext: true,
      border: { top: { style: BorderStyle.DASHED, size: 6, color: "999999" }, bottom: { style: BorderStyle.DASHED, size: 6, color: "999999" } },
    }));
  }
  out.push(centered([text(`Рисунок ${b.number} – `), ...inline(b.title)], { spacing: { before: 0, after: 6 * PT, line: LINE } }));
  return out;
}

function table(b) {
  const cols = b.rows[0].length;
  // Ширина столбцов — по объёму текста в них (но не уже 12 % и не уже самого длинного слова): при равных столбцах
  // короткие колонки пустуют, длинные растягивают строки вниз — таблица выходит выше, чем нужно
  const plain = (c) => String(c).replace(/[*`_]/g, "");
  const need = Array.from({ length: cols }, (_, j) => {
    const cells = b.rows.map((r) => plain(r[j] ?? ""));
    const avg = cells.reduce((x, c) => x + c.length, 0) / cells.length;
    const word = Math.max(...cells.flatMap((c) => c.split(/\s+/)).map((w) => w.length));
    return { weight: Math.max(avg, 4), min: Math.max(0.12 * TEXT_WIDTH, Math.min(word * 125 + 200, 0.4 * TEXT_WIDTH)) };
  });
  const total = need.reduce((x, n) => x + n.weight, 0);
  let widths = need.map((n) => Math.max(n.min, (n.weight / total) * TEXT_WIDTH));
  const k = TEXT_WIDTH / widths.reduce((x, y) => x + y, 0);
  widths = widths.map((w) => Math.floor(w * k));
  widths[cols - 1] += TEXT_WIDTH - widths.reduce((x, y) => x + y, 0);
  // Таблица не разрывается между страницами: все строки «держатся» за следующую (длинней страницы — Word всё же перенесёт,
  // тогда строка заголовков повторится на продолжении)
  const keepRowsTogether = true;
  return [
    new Paragraph({
      children: [text(`Таблица ${b.number} – `), ...inline(b.caption ?? "[[название таблицы]]")],
      alignment: AlignmentType.LEFT, keepNext: true, spacing: { before: 12 * PT, after: 0, line: LINE },
    }),
    new Table({
      width: { size: TEXT_WIDTH, type: WidthType.DXA }, columnWidths: widths,
      rows: b.rows.map((r, i) => new TableRow({
        tableHeader: i === 0, cantSplit: true,
        children: r.map((c, j) => new TableCell({
          width: { size: widths[j], type: WidthType.DXA }, verticalAlign: VerticalAlign.TOP,
          margins: { left: 80, right: 80, top: 20, bottom: 20 },
          children: [new Paragraph({
            children: inline(c, { size: TABLE_SIZE, bold: i === 0 }),
            alignment: i === 0 ? AlignmentType.CENTER : AlignmentType.LEFT,
            spacing: { line: 240 },
            keepNext: keepRowsTogether && i < b.rows.length - 1,
          })],
        })),
      })),
    }),
    gap6(),   // 6 пт после таблицы
  ];
}

const listing = (lines) => lines.map((l, i) => new Paragraph({
  children: [text(l.length ? l : " ", { font: CODE_FONT, size: 24 })], alignment: AlignmentType.LEFT,
  spacing: { line: 240, before: i === 0 ? 6 * PT : 0, after: i === lines.length - 1 ? 6 * PT : 0 },
}));

// Список источников — в порядке первого упоминания (методичка ФИТ); не упомянутые — в конце, с пометкой
let listInstance = 0;
let referencesDone = false;
function references() {
  if (referencesDone) return [];   // список, разорванный пустой строкой или подзаголовком, — выводится один раз
  referencesDone = true;
  const ordered = [...citedInList.map((k) => refItems.find((r) => r.key === k)), ...refItems.filter((r) => !citedInList.includes(r.key))];
  const uncited = refItems.length - citedInList.length;
  if (uncited) warn(`источников без ссылок в тексте: ${uncited}`);
  const inst = ++listInstance;
  return ordered.map((r) => new Paragraph({
    children: [...inline(r.text), ...(citedInList.includes(r.key) ? [] : [text(" — нет ссылки в тексте", { highlight: "yellow" })])],
    alignment: AlignmentType.JUSTIFIED, spacing: { line: LINE }, numbering: { reference: "refs", level: 0, instance: inst },
  }));
}

function render(b) {
  switch (b.type) {
    case "para": return [body(inline(b.text))];
    case "appendix": return [structuralHeading(`ПРИЛОЖЕНИЕ ${b.letter}`, b.title)];
    case "heading": return [b.level === 1 && !/^\d/.test(b.title) ? structuralHeading(b.title) : sectionHeading(b.title, b.level)];
    case "code": return listing(b.lines);
    case "figure": return figure(b);
    case "table": return table(b);
    case "refs": return references();
    case "list": {
      const inst = ++listInstance;
      return b.items.map((it) => new Paragraph({
        children: inline(it.text), alignment: AlignmentType.JUSTIFIED, spacing: { line: LINE },
        numbering: { reference: it.ordered ? "numbered" : "dash", level: 0, instance: inst },
      }));
    }
    default: throw new Error(`неизвестный блок ${b.type}`);
  }
}

// ---- титульный лист (Приложение 1 методички) ----
function titlePage() {
  const m = meta, c = (t, o = {}) => centered([text(t, o)]);
  const field = (label, value) => new Paragraph({
    children: [text(`${label} `), ...inline(value)], indent: { left: Math.round(75 * MM) }, spacing: { line: LINE },
  });
  return [
    ...m.university.map((l) => c(l, /МОСКОВСКИЙ/.test(l) ? { bold: true } : {})),
    new Paragraph({ children: [], spacing: { before: 1700 } }),
    c("КУРСОВОЙ ПРОЕКТ", { bold: true }),
    c(`По курсу «${m.discipline}»`),
    new Paragraph({ children: [], spacing: { before: 12 * PT } }),
    c("ТЕМА"),
    centered(inline(`«${m.topic}»`), { spacing: { line: LINE } }),
    new Paragraph({ children: [], spacing: { before: 1100 } }),
    field("Выполнил:", m.student.full),
    field("", `студент ${m.student.course} курса, группа ${m.student.group}`),
    new Paragraph({ children: [], spacing: { before: 12 * PT } }),
    field("Проверил:", m.teacher.full),
    field("", m.teacher.position),
    new Paragraph({ children: [], spacing: { before: 700 } }),
    c(`${m.city}, ${m.year}`),
  ];
}

// ---- задание (Приложение 2 методички) ----
function assignment() {
  const a = meta.assignment, s = meta.student, t = meta.teacher;
  const t12 = (x, o = {}) => text(x, { size: 24, ...o });
  const c = (x, o = {}) => centered([t12(x, o)], { spacing: { line: 240 } });
  const right = (runs, extra = {}) => new Paragraph({ children: runs, indent: { left: Math.round(95 * MM) }, spacing: { line: 240 }, ...extra });
  const p = (runs, extra = {}) => new Paragraph({ children: runs, spacing: { line: 240, before: 0, after: 0 }, alignment: AlignmentType.JUSTIFIED, ...extra });
  const widths = [Math.round(TEXT_WIDTH * 0.60), Math.round(TEXT_WIDTH * 0.11), Math.round(TEXT_WIDTH * 0.13)];
  widths.push(TEXT_WIDTH - widths.reduce((x, y) => x + y, 0));
  const cell = (x, w, o = {}) => new TableCell({
    width: { size: w, type: WidthType.DXA }, margins: { left: 60, right: 60, top: 10, bottom: 10 },
    children: [new Paragraph({ children: inline(x, { size: 18, ...o }), spacing: { line: 240 }, alignment: o.center ? AlignmentType.CENTER : AlignmentType.LEFT })],
  });
  return [
    ...meta.university.map((l, i) => centered([t12(l, /МОСКОВСКИЙ/.test(l) ? { bold: true } : {})], { spacing: { line: 240 }, pageBreakBefore: i === 0 })),
    right([t12("УТВЕРЖДАЮ")], { spacing: { line: 240, before: 3 * PT } }),
    right([t12("заведующий кафедрой")]),
    right([t12("_______________ / "), ...inline(a.head, { size: 24 }), t12(" /")]),
    right([t12("«____» _______________ 20____ г.")]),
    centered([t12("ЗАДАНИЕ", { bold: true })], { spacing: { line: 240, before: 3 * PT } }),
    c("на выполнение курсового проекта"),
    p([t12("обучающемуся "), ...inline(s.dative, { size: 24 })]),
    p([t12(`группы ${s.group}, ${s.course} курса, направления подготовки `), ...inline(a.direction, { size: 24 })]),
    p([t12(`по дисциплине «${meta.discipline}»`)]),
    p([t12("1. Исходные данные к проекту:", { bold: true })], { spacing: { before: 3 * PT, line: 240 } }),
    ...a.source.map((x) => p(inline(`– ${x}`, { size: 24 }), { indent: { firstLine: INDENT } })),
    p([t12("2. Содержание задания — перечень вопросов, подлежащих разработке:", { bold: true })], { spacing: { before: 3 * PT, after: 3 * PT, line: 240 } }),
    new Table({
      width: { size: TEXT_WIDTH, type: WidthType.DXA }, columnWidths: widths,
      rows: [
        new TableRow({ tableHeader: true, children: ["Разрабатываемый вопрос", "Объём от всего задания, %", "Срок выполнения", "Примечание"].map((h, j) => cell(h, widths[j], { bold: true, center: true })) }),
        ...a.rows.map((r) => new TableRow({ cantSplit: true, children: [
          cell(r.q, widths[0], r.section ? { bold: true } : {}), cell(String(r.pct ?? ""), widths[1], { center: true }),
          cell(r.due ?? "", widths[2], { center: true }), cell(r.note ?? "", widths[3]),
        ] })),
      ],
    }),
    p([t12("Руководитель курсового проекта: "), ...inline(t.position, { size: 24 }), t12(` ___________ ${t.short}`)], { spacing: { before: 3 * PT, after: 0, line: 240 } }),
    p([t12(`Дата выдачи задания ${a.issued ?? "«____» _____________ 20____ г."}`)]),
    p([t12(`Дата сдачи выполненного проекта ${a.due ?? "«____» _____________ 20____ г."}`)]),
    p([t12(`Задание принял к исполнению «____» _____________ 20____ г. ___________ ${s.short}`)]),
  ];
}

// meta.json: поля, без которых титул и задание выйдут с «undefined»
for (const k of ["discipline", "topic", "city", "year", "student.full", "student.short", "student.dative", "student.course",
  "student.group", "teacher.full", "teacher.short", "teacher.position", "assignment.head", "assignment.direction"]) {
  if (k.split(".").reduce((o, x) => o?.[x], meta) === undefined) warn(`meta.json: нет поля ${k}`);
}

// ---- содержание ----
// Строки содержания — заголовки 1-го и 2-го уровня и приложения, с номерами страниц. Номера берёт preview.sh из PDF первого
// прохода (toc-pages.json рядом, в git); без файла номера — «…». Полей в документе, кроме номеров страниц, нет —
// Word не спрашивает «обновить поля?».
// Готовый текст, а не поле Word: содержание видно в любой программе (LibreOffice, WPS, просмотр в браузере), без «обновить поля»
function tocEntries() {
  const list = [];
  for (const { blocks } of doc) for (const b of blocks) {
    if (b.type === "appendix") list.push({ level: 1, key: `ПРИЛОЖЕНИЕ ${b.letter}`, text: `Приложение ${b.letter}. ${b.title ?? ""}`.trim() });
    else if (b.type === "heading" && b.level <= 2) {
      const structural = b.level === 1 && !/^\d/.test(b.title);
      list.push({ level: structural ? 1 : b.level, key: b.title, text: b.title });
    }
  }
  return list;
}
function contents() {
  const file = path.join(path.dirname(fileURLToPath(import.meta.url)), "toc-pages.json");
  const pages = fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, "utf8")) : {};
  // Номера страниц берёт preview.sh из PDF LibreOffice (поле Word «Оглавление» LibreOffice не заполняет, а записку
  // открывают не только в Word): ему нужен список пунктов — в файл из TOC_ENTRIES_OUT
  if (process.env.TOC_ENTRIES_OUT) fs.writeFileSync(process.env.TOC_ENTRIES_OUT, JSON.stringify(tocEntries(), null, 1));
  return tocEntries().map((e) => new Paragraph({
    children: [text(e.text), new TextRun({ children: [new Tab()] }), text(String(pages[e.key] ?? "…"))],
    tabStops: [{ type: TabStopType.RIGHT, position: TEXT_WIDTH, leader: LeaderType.DOT }],
    indent: { left: e.level === 2 ? INDENT : 0, hanging: 0 },
    spacing: { line: LINE, before: 0, after: 0 }, alignment: AlignmentType.LEFT,
  }));
}

// ---- сборка ----
const mainChildren = [
  // лист замечаний — для руководителя
  new Paragraph({ children: [text("ЛИСТ ЗАМЕЧАНИЙ", { bold: true })], alignment: AlignmentType.CENTER, spacing: { line: LINE, after: 6 * PT } }),
  new Paragraph({ children: [text("СОДЕРЖАНИЕ", { bold: true })], alignment: AlignmentType.CENTER, pageBreakBefore: true, spacing: { line: LINE, after: 6 * PT } }),
  ...contents(),
];
for (const { blocks } of doc) for (const b of blocks) mainChildren.push(...render(b));

const heading = (size) => ({
  run: { font: FONT, size, bold: true, color: "000000" },
  paragraph: { spacing: { before: 12 * PT, after: 6 * PT, line: LINE }, keepNext: true, keepLines: true },
});

const docx = new Document({
  creator: meta.student.full,
  title: meta.topic,
  hyphenation: { autoHyphenation: true },
  styles: {
    default: {
      document: { run: { font: FONT, size: SIZE, color: "000000" }, paragraph: { spacing: { line: LINE } } },
      heading1: heading(SIZE), heading2: heading(SIZE), heading3: heading(SIZE),
    },
  },
  numbering: {
    config: [
      { reference: "dash", levels: [{ level: 0, format: LevelFormat.BULLET, text: "–", alignment: AlignmentType.LEFT,
        style: { paragraph: { indent: { left: INDENT + 360, hanging: 360 } } } }] },
      { reference: "numbered", levels: [{ level: 0, format: LevelFormat.DECIMAL, text: "%1)", alignment: AlignmentType.LEFT,
        style: { paragraph: { indent: { left: INDENT + 360, hanging: 360 } } } }] },
      { reference: "refs", levels: [{ level: 0, format: LevelFormat.DECIMAL, text: "%1.", alignment: AlignmentType.LEFT,
        style: { paragraph: { indent: { left: INDENT + 420, hanging: 420 } } } }] },
    ],
  },
  sections: [
    // титул и задание — без номера страницы, но в общем счёте
    { properties: { page: { size: PAGE, margin: MARGIN } }, children: [...titlePage(), ...assignment()] },
    {
      properties: { page: { size: PAGE, margin: MARGIN } },
      footers: { default: new Footer({ children: [new Paragraph({ alignment: AlignmentType.CENTER, children: [new TextRun({ children: [PageNumber.CURRENT] })] })] }) },
      children: mainChildren,
    },
  ],
});

// Переносы в заголовках запрещены (методичка, раздел 3), а в остальном тексте включены. В библиотеке docx запрета
// переноса нет — дописываем <w:suppressAutoHyphens/> в стили заголовков прямо в styles.xml (место — по схеме OOXML:
// после keepNext/keepLines/pageBreakBefore, перед spacing)
async function suppressHeadingHyphens(buffer) {
  const zip = await JSZip.loadAsync(buffer, { createFolders: false });
  let styles = await zip.file("word/styles.xml").async("string");
  let patched = 0;
  styles = styles.replace(/<w:style\b[^>]*w:styleId="Heading[1-3]"[^>]*>[\s\S]*?<\/w:style>/g, (st) => {
    if (st.includes("suppressAutoHyphens")) return st;
    const out = st.replace(/(<w:pPr>[\s\S]*?)(<w:spacing\b|<w:ind\b|<w:jc\b|<w:outlineLvl\b|<\/w:pPr>)/, (_, head, next) => `${head}<w:suppressAutoHyphens/>${next}`);
    if (out !== st) patched++;
    return out;
  });
  if (patched !== 3) throw new Error(`запрет переносов: ожидалось 3 стиля заголовков, исправлено ${patched} — проверить styles.xml`);
  // Таблицы — явный стиль «чёрные рамки, без заливки и выделения строк». Без стиля часть программ (WPS, OnlyOffice,
  // просмотр в браузере) подставляет свой стиль по умолчанию — таблицы становились синими
  const black = (e) => `<w:${e} w:val="single" w:sz="4" w:space="0" w:color="000000"/>`;
  styles = styles.replace("</w:styles>", `<w:style w:type="table" w:customStyle="1" w:styleId="RyndaTable"><w:name w:val="Rynda Table"/>` +
    `<w:uiPriority w:val="59"/><w:qFormat/><w:tblPr><w:tblBorders>${["top", "left", "bottom", "right", "insideH", "insideV"].map(black).join("")}` +
    `</w:tblBorders></w:tblPr></w:style></w:styles>`);
  zip.file("word/styles.xml", styles);
  let docXml = await zip.file("word/document.xml").async("string");
  const tables = (docXml.match(/<w:tblPr>/g) ?? []).length;
  docXml = docXml.replace(/<w:tblPr>/g, `<w:tblPr><w:tblStyle w:val="RyndaTable"/>`)
    .replace(/<\/w:tblPr>/g, `<w:tblLook w:val="0000" w:firstRow="0" w:lastRow="0" w:firstColumn="0" w:lastColumn="0" w:noHBand="1" w:noVBand="1"/></w:tblPr>`)
    .replace(/(<w:(?:tblBorders|tcBorders)>[\s\S]*?<\/w:(?:tblBorders|tcBorders)>)/g, (b) => b.replace(/w:color="auto"/g, 'w:color="000000"'));
  if (tables === 0) throw new Error("в document.xml нет таблиц — стиль таблиц не применён (сменилась версия docx?)");
  zip.file("word/document.xml", docXml);

  // Две ошибки схемы в том, что пишет сама docx 9.5.1 (проверено validate.py): Word на них может сказать «файл
  // повреждён». 1) <w:autoHyphenation> в settings.xml стоит после updateFields, а по схеме — раньше evenAndOddHeaders
  // и всего, что идёт за ним; 2) <w:highlightCs> в схеме нет — подсветке хватает <w:highlight>
  let settings = await zip.file("word/settings.xml").async("string");
  const hyph = settings.match(/<w:autoHyphenation\b[^>]*\/>/)?.[0];
  if (!hyph) throw new Error("в settings.xml нет <w:autoHyphenation> — переносы в тексте не включились (сменилась версия docx?)");
  settings = settings.replace(hyph, "");
  // всё, что по схеме CT_Settings (ECMA-376) идёт после autoHyphenation, — по порядку
  const after = ["consecutiveHyphenLimit", "hyphenationZone", "doNotHyphenateCaps", "showEnvelope", "summaryLength",
    "clickAndTypeStyle", "defaultTableStyle", "evenAndOddHeaders", "bookFoldRevPrinting", "bookFoldPrinting",
    "bookFoldPrintingSheets", "drawingGridHorizontalSpacing", "drawingGridVerticalSpacing", "displayHorizontalDrawingGridEvery",
    "displayVerticalDrawingGridEvery", "doNotUseMarginsForDrawingGridOrigin", "drawingGridHorizontalOrigin",
    "drawingGridVerticalOrigin", "doNotShadeFormData", "noPunctuationKerning", "characterSpacingControl", "printTwoOnOne",
    "strictFirstAndLastChars", "noLineBreaksAfter", "noLineBreaksBefore", "savePreviewPicture", "doNotValidateAgainstSchema",
    "saveInvalidXml", "ignoreMixedContent", "alwaysShowPlaceholderText", "doNotDemarcateInvalidXml", "saveXmlDataOnly",
    "useXSLTWhenSaving", "saveThroughXslt", "showXMLTags", "alwaysMergeEmptyNamespace", "updateFields", "hdrShapeDefaults",
    "footnotePr", "endnotePr", "compat", "docVars", "rsids", "mathPr", "attachedSchema", "themeFontLang", "clrSchemeMapping",
    "doNotIncludeSubdocsInStats", "doNotAutoCompressPictures", "forceUpgrade", "captions", "readModeInkLockDown", "smartTagType",
    "schemaLibrary", "shapeDefaults", "doNotEmbedSmartTags", "decimalSymbol", "listSeparator"];
  const at = Math.min(...after.map((e) => settings.search(new RegExp(`<w:${e}[\\s/>]`))).filter((x) => x >= 0), settings.indexOf("</w:settings>"));
  settings = settings.slice(0, at) + hyph + settings.slice(at);
  zip.file("word/settings.xml", settings);
  const document = await zip.file("word/document.xml").async("string");
  zip.file("word/document.xml", document.replace(/<w:highlightCs\b[^>]*\/>/g, ""));
  // записи-папки (word/, _rels/…) пишут docx и zip.file(); с ними Word в облаке может не открыть файл — убираем только
  // сами записи, перед упаковкой (zip.remove удалил бы и содержимое папки)
  for (const [name, entry] of Object.entries(zip.files)) if (entry.dir) delete zip.files[name];
  return zip.generateAsync({ type: "nodebuffer", compression: "DEFLATE" });
}

fs.writeFileSync(outFile, await suppressHeadingHyphens(await Packer.toBuffer(docx)));

// ---- итог: сначала замечания, потом счёт заготовок, последней строкой — результат ----
const withoutCode = (md) => md.replace(/^```[^\n]*\n[\s\S]*?(?:^```[^\n]*$|(?![\s\S]))/gm, "");
const placeholders = [...parts.map((f) => withoutCode(readPart(f))), metaText].reduce((n, s) => n + (s.match(/\[\[/g) ?? []).length, 0);
const allFigs = doc.flatMap((d) => d.blocks).filter((b) => b.type === "figure").length;
const allTabs = doc.flatMap((d) => d.blocks).filter((b) => b.type === "table").length;
for (const w of warnings) console.log(`  внимание: ${w}`);
const summary = `${path.relative(process.cwd(), outFile)} — частей ${parts.length}, рисунков ${allFigs}, таблиц ${allTabs} (с приложениями), ` +
  `источников со ссылками ${citedInList.length} из ${refItems.length}; незаполненных заготовок [[…]]: ${placeholders}; замечаний: ${warnings.length}`;
if (!warnings.length && !placeholders) console.log(`готово: ${summary}`);
else {
  console.log(`собрано, но не готово к сдаче: ${summary}`);
  if (strict) process.exit(1);
}
