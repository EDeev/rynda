#!/usr/bin/env python3
"""Номера страниц для содержания записки: ищет в PDF (из LibreOffice) страницу каждого заголовка из списка build-docx.mjs.
Заголовки идут по порядку, поэтому поиск — дальше предыдущего найденного и после страницы самого содержания;
заголовок узнаётся по началу строки (длинные переносятся). Номер страницы — номер листа PDF: титульный лист и задание
считаются, как требует ГОСТ 7.32. Запуск: toc-pages.py <pdf> <entries.json> <toc-pages.json>; код 2 — что-то не найдено."""
import json, re, subprocess, sys

pdf, entries_file, out = sys.argv[1:4]
entries = json.load(open(entries_file, encoding="utf-8"))
pages = int(re.search(r"^Pages:\s+(\d+)", subprocess.run(["pdfinfo", pdf], capture_output=True, text=True).stdout, re.M)[1])
norm = lambda s: re.sub(r"\s+", " ", s.replace("­", "")).strip().casefold()
texts = [[norm(l) for l in subprocess.run(["pdftotext", "-f", str(p), "-l", str(p), "-layout", pdf, "-"],
                                             capture_output=True, text=True).stdout.splitlines() if l.strip()]
         for p in range(1, pages + 1)]

start = next(i for i, lines in enumerate(texts) if any(l == "содержание" for l in lines)) + 1
result, missing, page = {}, [], start
for e in entries:
    head = norm(e["key"])[:45]
    found = next((i for i in range(page, pages) if any(l.startswith(head) for l in texts[i])), None)
    if found is None:
        missing.append(e["key"]); continue
    result[e["key"]] = found + 1
    page = found
json.dump(result, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
if missing:
    print("✗ в PDF не найдены заголовки: " + "; ".join(missing), file=sys.stderr); sys.exit(2)
