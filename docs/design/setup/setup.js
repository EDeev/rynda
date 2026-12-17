/* Макет Rynda 2.0. Всё ненастоящее: адреса example.org и домашняя сеть, проверки идут по таймеру */
const I = {
  dns:'<rect x="3" y="4" width="18" height="7" rx="2.5"/><rect x="3" y="13" width="18" height="7" rx="2.5"/><path d="M7 7.5h.01M7 16.5h.01"/>',
  globe:'<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c3 3.2 3 14.8 0 18M12 3c-3 3.2-3 14.8 0 18"/>',
  bell:'<path d="M6 17v-6a6 6 0 1 1 12 0v6l1.5 2h-15z"/><path d="M10 21.5h4"/>',
  hist:'<path d="M3.5 12a8.5 8.5 0 1 0 2.6-6.1L3.5 8.5"/><path d="M3.5 4v4.5H8M12 7.5V12l3 2"/>',
  tune:'<path d="M4 7h9M17 7h3M4 17h3M11 17h9"/><circle cx="15" cy="7" r="2"/><circle cx="9" cy="17" r="2"/>',
  db:'<ellipse cx="12" cy="6" rx="8" ry="3"/><path d="M4 6v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3"/>',
  port:'<path d="M9 3v5M15 3v5M6 8h12v3a6 6 0 0 1-12 0zM12 17v4"/>',
  link:'<path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1"/><path d="M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1"/>',
  layers:'<path d="M12 3l9 5-9 5-9-5z"/><path d="M3 12.5l9 5 9-5M3 16.5l9 5 9-5"/>',
  clock:'<circle cx="12" cy="12" r="8.5"/><path d="M12 7.5V12l3 2"/>', bolt:'<path d="M13 3L5 13.5h6L10 21l8-10.5h-6z"/>', search:'<circle cx="11" cy="11" r="6.5"/><path d="M20 20l-4.2-4.2"/>',
  ext:'<path d="M14 4h6v6M20 4l-9 9M18 14v4a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4"/>',
  plus:'<path d="M12 5v14M5 12h14"/>', x:'<path d="M6 6l12 12M18 6L6 18"/>', check:'<path d="M5 12.5l4.5 4.5L19 7.5"/>',
  back:'<path d="M19 12H5M11 6l-6 6 6 6"/>', chev:'<path d="M9 5l7 7-7 7"/>', spin:'<path d="M12 4a8 8 0 1 0 8 8"/>', warn:'<path d="M12 4l9 16H3z"/><path d="M12 10v4M12 17h.01"/>',
  lock:'<rect x="5" y="10.5" width="14" height="9.5" rx="3"/><path d="M8 10.5V8a4 4 0 0 1 8 0v2.5"/>',
  copy:'<rect x="8" y="8" width="12" height="12" rx="3"/><path d="M16 8V6a2 2 0 0 0-2-2H6a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2h2"/>',
  trash:'<path d="M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13"/>', qr:'<rect x="4" y="4" width="6" height="6" rx="1.5"/><rect x="14" y="4" width="6" height="6" rx="1.5"/><rect x="4" y="14" width="6" height="6" rx="1.5"/><path d="M14 14h2v2M20 14v6h-4"/>',
};
const i = n => `<svg class="i" viewBox="0 0 24 24">${I[n]}</svg>`;
const esc = s => String(s ?? '').replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
const ARC = [[20.06,53.98,285,'#8C3A0C'],[28.08,40.08,315,'#A8480F'],[41.98,32.06,345,'#BF5A1A'],[58.02,32.06,375,'#CC6320'],[71.92,40.08,405,'#E07A3A'],[79.94,53.98,435,'#6DD8CA']];
const mark = `<div class="mark"><svg viewBox="0 0 100 100"><path d="M50 2C86 2 98 14 98 50S86 98 50 98 2 86 2 50 14 2 50 2Z" fill="var(--pri-c)"/><g transform="translate(50 50) scale(.74) translate(-50 -50)">${ARC.map(a => `<g transform="translate(${a[0]} ${a[1]}) rotate(${a[2]})"><rect x="-6" y="-11" width="12" height="22" rx="6" fill="${a[3]}"/></g>`).join('')}<circle cx="50" cy="66" r="8" fill="#A8480F"/></g></svg></div>`;
/* Рисунок, похожий на QR: настоящего кода в макете нет */
const qr = (() => { let s = 7, r = ''; const eye = (x, y) => `<path d="M${x} ${y}h7v7h-7zM${x+1} ${y+1}v5h5v-5z" fill-rule="evenodd"/><rect x="${x+2}" y="${y+2}" width="3" height="3"/>`;
  for (let y = 0; y < 25; y++) for (let x = 0; x < 25; x++) { if ((x < 8 && y < 8) || (x > 16 && y < 8) || (x < 8 && y > 16)) continue; s = (s * 1103515245 + 12345) & 0x7fffffff; if (s >> 16 & 1) r += `<rect x="${x}" y="${y}" width="1.03" height="1.03"/>`; }
  return `<svg class="qr" viewBox="0 0 25 25">${r}${eye(0,0)}${eye(18,0)}${eye(0,18)}</svg>`; })();

const PASS = 'vK7r-Qm2x-9TfL';   // придуман для макета
const DB = {
  pg:    { name:'PostgreSQL', port:5432, cmd:`CREATE USER rynda WITH PASSWORD '${PASS}';\nGRANT pg_monitor TO rynda;`, where:'Выполните в psql от имени администратора базы', fix:'GRANT pg_monitor TO rynda;', listen:'listen_addresses в postgresql.conf' },
  my:    { name:'MySQL / MariaDB', port:3306, cmd:`CREATE USER 'rynda'@'192.168.1.5' IDENTIFIED BY '${PASS}';\nGRANT PROCESS, REPLICATION CLIENT ON *.* TO 'rynda'@'192.168.1.5';`, where:'Выполните в клиенте mysql от имени root', fix:`GRANT PROCESS ON *.* TO 'rynda'@'192.168.1.5';`, listen:'bind-address в настройках MySQL' },
  redis: { name:'Redis / Valkey', port:6379, cmd:`ACL SETUSER rynda on >${PASS} +ping +info`, where:'Выполните в redis-cli', fix:'ACL SETUSER rynda +info', listen:'bind в redis.conf' },
};
const KINDS = [
  ['site','globe','Сайт','Открывается ли, скорость, сертификат'], ['server','dns','Сервер','Процессор, память, диск'],
  ['db','db','База данных','PostgreSQL, MySQL, Redis'], ['port','port','Порт или адрес','SSH, почта, игровой сервер'], ['link','link','Ссылка','Кнопка в каталоге, без проверки'],
];
const SCENES = [['install','Установка'],['join','Подключение'],['empty','Первый экран'],['full','Когда всё добавлено']];
const HINTS = {
  install:'На сервере две команды: поставить пакет и запустить мастер. Справа можно выбрать, что у человека уже есть.',
  join:'Приложение открыли первый раз. Нажмите "Сканировать код" или введите его руками.',
  empty:'Ничего чужого: новая установка пустая. Нажмите "Добавить" и пройдите любой вид до конца.',
  full:'Это нынешняя Rynda, только серверы придуманы. Бирюзовой рамкой обведено новое в 2.0, остальное как сейчас. Замок: запись пришла из файла rynda.yml.',
};
const full = () => ({
  server:[{n:'Домашний сервер',c:'HOME',d:'192.168.1.5',cpu:12,ram:58,disk:41,swap:4,up:'54 д',load:'0,31'},{n:'Сервер в облаке',c:'VPS',d:'203.0.113.20',cpu:31,ram:66,disk:72,swap:28,up:'5 д',load:'0,84',file:1},
    {n:'Почта',c:'MAIL',d:'203.0.113.21',cpu:6,ram:47,disk:38,swap:0,up:'120 д',load:'0,05'},{n:'Резервные копии',c:'BACKUP',d:'192.168.1.9',cpu:9,ram:33,disk:81,swap:2,up:'17 д',load:'0,12'}],
  site:[{n:'Мой сайт',d:'example.org',v:'142 мс'},{n:'Блог',d:'blog.example.org',v:'208 мс'},{n:'Магазин',d:'shop.example.org',v:'сбой',bad:1,file:1}],
  port:[{n:'SSH домашнего сервера',d:'192.168.1.5:22',v:'отвечает'}], link:[{n:'Панель провайдера',d:'hosting.example.com'}],
  db:[{n:'Основная',d:'PostgreSQL · 192.168.1.5:5432',t:'pg',v:'4 мс',con:18,max:100,size:'2,4 ГБ'},{n:'Магазин',d:'MySQL · 203.0.113.20:3306',t:'my',v:'11 мс',con:64,max:151,size:'860 МБ',file:1}],
});
const none = () => ({server:[],site:[],port:[],link:[],db:[]});
const q = new URLSearchParams(location.search);
let S = { scene:q.get('scene') || 'empty', theme:q.get('theme') || 'light', tab:'server', items:none(), sheet:null, join:'start', fail:'ok', pg:'own', prom:'none', relay:'on', lang:'ru', mark:'on', cat:'all', open:null, toast:null };
let timers = [];
const later = (f, t) => timers.push(setTimeout(f, t));
const stop = () => { timers.forEach(clearTimeout); timers = []; };

// ---------- шапка макета ----------
function toolbar() {
  const seg = (key, list) => `<div class="seg">${list.map(([v, t]) => `<button data-a="set:${key}:${v}" class="${S[key] === v ? 'on' : ''}">${t}</button>`).join('')}</div>`;
  document.getElementById('tb').innerHTML = `<div class="brand">Rynda 2.0 · макет</div><div class="grp">${seg('scene', SCENES)}</div>
    <div class="grp">Проверка ${seg('fail', [['ok','Всё хорошо'],['port','Порт закрыт'],['pass','Не тот пароль'],['rights','Мало прав']])}</div><div class="grp">Новое ${seg('mark', [['on','Обвести'],['off','Нет']])}</div><div class="grp">${seg('theme', [['light','Светлая'],['dark','Тёмная']])}</div>`;
  document.getElementById('hint').textContent = HINTS[S.scene];
}

// ---------- установка ----------
function terminal() {
  const own = S.pg === 'own', prom = S.prom !== 'none', far = S.prom === 'far', step = (n, t) => `\n<span class="o">${n} из 4. ${t}</span>\n`;
  return `<div class="term"><div class="tt">Терминал сервера, где ставится Rynda</div><pre><span class="m">$</span> <span class="in">sudo apt install ./rynda-server_2.0.0_amd64.deb</span>
<span class="m">Установлено. Дальше запустите: sudo rynda-setup</span>
<span class="m">$</span> <span class="in">sudo rynda-setup</span>
${step(1, 'База для самой Rynda')}${own ? `На сервере найдена PostgreSQL 18. Использовать её? [Д/н] <span class="in">д</span>
<span class="g">✓</span> Создана отдельная база rynda, остальные базы не тронуты` : `PostgreSQL не найдена. Поставить её из пакетов системы? [Д/н] <span class="in">д</span>
<span class="g">✓</span> PostgreSQL поставлена, база rynda создана
<span class="m">  Есть база на другом сервере? Ответьте "н" и введите её адрес</span>`}
${step(2, 'Графики и оповещения')}${prom ? `${far ? `На этом сервере Prometheus нет. Он есть на другом? [д/Н] <span class="in">д</span>
Адрес: <span class="in">https://prometheus.example.org</span>` : `Найден Prometheus на 127.0.0.1:9090. Использовать его? [Д/н] <span class="in">д</span>`}
<span class="g">✓</span> Подключился, второй ставить не буду. Вижу 3 сервера и 12 сайтов, они уже в приложении
<span class="y">!</span> Чтобы добавлять новое из приложения, один раз вставьте это в prometheus.yml${far ? ' на том сервере' : ''}:
<span class="m">  scrape_configs:
    - job_name: rynda
      http_sd_configs:
        - url: ${far ? 'https://rynda.example.org' : 'http://127.0.0.1:8791'}/rynda/sd
          authorization: { credentials: 7Hq2mXw9 }</span>
Вставили? Enter, чтобы проверить, "п", чтобы пропустить
<span class="g">✓</span> Prometheus видит Rynda, добавлять можно из приложения` : `Prometheus не найден. Поставить его из пакетов системы? [Д/н] <span class="in">д</span>
<span class="g">✓</span> Prometheus и Alertmanager поставлены и настроены
<span class="m">  История хранится 30 дней, срок можно поменять</span>`}
${step(3, 'Адрес для приложения')}Домен, если есть (Enter, если нет): <span class="in">rynda.example.org</span>
<span class="g">✓</span> Сертификат получен, адрес открывается снаружи
${step(4, 'Уведомления на телефон')}Отправлять через сервис Rynda? Текст шифруется, его видит только ваш телефон. [Д/н] <span class="in">${S.relay === 'on' ? 'д' : 'н'}</span>
${S.relay === 'on' ? '<span class="g">✓</span> Готово, настраивать ничего не нужно' : '<span class="y">!</span> Уведомления будут приходить, только пока приложение открыто'}

<span class="g">Готово.</span> Откройте Rynda на телефоне или компьютере и введите код. Он действует 15 минут:
${qr}<span class="in">  RY-4K7M-92XD</span></pre></div>
  <div class="tside">
    <div class="card"><h4>Что у человека уже есть</h4><p>Своя PostgreSQL</p>${two('pg', [['own','Есть'],['none','Нет']])}<p style="margin-top:14px">Свой Prometheus</p>${two('prom', [['own','Здесь же'],['far','На другом'],['none','Нет']])}<p style="margin-top:14px">Уведомления</p>${two('relay', [['on','Через сервис'],['off','Без него']])}</div>
    <div class="card"><h4>Что ставится</h4><p style="margin:0">Одна служба <b>rynda-server</b>${own ? '' : ', PostgreSQL'}${prom ? '' : ', Prometheus, Alertmanager'}. Docker не нужен.</p></div>
  </div>`;
}
const two = (key, l) => `<div class="seg">${l.map(([v, t]) => `<button data-a="set:${key}:${v}" class="${S[key] === v ? 'on' : ''}">${t}</button>`).join('')}</div>`;

// ---------- приложение ----------
const TABS = [['server','dns','Серверы'],['site','globe','Сайты'],['db','db','Базы'],['alerts','bell','Алерты'],['hist','hist','История']];
function app(phone) {
  if (S.scene === 'join') return `<div class="app"><div class="main">${join(phone)}</div></div>`;
  /* На компьютере "Сервисы" остаются отдельной вкладкой, как в 1.1; на телефоне они на странице сервера */
  const tabs = (phone ? TABS : [TABS[0], ['svc','layers','Сервисы'], ...TABS.slice(1)]).map(([k, ic, t]) => `<button data-a="tab:${k}" ${k === 'db' ? 'data-new' : ''} class="${S.tab === k ? 'on' : ''}"><span class="pill">${i(ic)}</span>${t}</button>`).join('');
  const main = `<div class="main"><div class="scroll"><div class="content">${screen(phone)}</div></div>${S.sheet ? sheet(phone) : ''}${S.toast ? `<div class="toast">${S.toast}</div>` : ''}</div>`;
  return phone
    ? `<div class="app"><div class="abar"><div class="logo" style="background:none;box-shadow:none">${mark.replace('class="mark"', 'class="mark" style="width:38px;height:38px"')}</div><span class="nm">Rynda</span><span class="sp"></span><button class="gear" data-new data-a="tab:settings">${i('tune')}</button></div>${main}<div class="nav">${tabs}</div></div>`
    : `<div class="app"><div class="rail"><div style="margin-bottom:14px">${mark.replace('class="mark"', 'class="mark" style="width:56px;height:56px"')}</div>${tabs}<div class="sp"></div><button data-a="tab:settings" class="${S.tab === 'settings' ? 'on' : ''}"><span class="pill">${i('tune')}</span>Настройки</button></div>${main}</div>`;
}
function head(title, sub, phone, add = true) {
  const btn = add ? (phone ? `<button class="abtn" data-new data-a="add">${i('plus')}Добавить</button>` : `<div class="r"><button class="abtn" data-new data-a="add">${i('plus')}Добавить</button><span class="live"><i></i>В сети</span></div>`) : '';
  return phone ? `<div class="mhead"><div><div class="h1">${title}</div><div class="sub">${sub}</div></div>${btn}</div>` : `<div class="dhead"><div><div class="h1">${title}</div><div class="sub">${sub}</div></div>${btn}</div>`;
}
const count = (n, a, b, c) => `${n} ${n % 10 === 1 && n % 100 !== 11 ? a : n % 10 > 1 && n % 10 < 5 && (n % 100 < 12 || n % 100 > 14) ? b : c}`;
const hello = (h, p, kind) => `<div class="hello">${mark}<h2>${h}</h2><p>${p}</p><button class="abtn big" data-a="${kind ? 'kind:' + kind : 'add'}">${i('plus')}Добавить</button></div>`;
const TINT = {server:'k-server',site:'k-site',db:'k-db',port:'k-port',link:'k-link'}, ICON = {server:'dns',site:'globe',db:'db',port:'port',link:'link'};
const row = (k, x, n) => `<button class="lk" data-a="item:${k}:${n}"><span class="${TINT[k]}"><span class="ic ki">${i(ICON[k])}</span></span><span class="lm"><span class="lt">${esc(x.n)}</span><span class="ld" style="display:block">${esc(x.d)}</span></span>${x.file ? `<span class="lockb" title="Из файла rynda.yml">${i('lock')}</span>` : ''}${x.v ? `<span class="v" style="${x.bad ? 'color:var(--err)' : ''}">${x.v}</span>` : ''}${k === 'link' ? '' : `<span class="st ${x.bad ? 'down' : 'ok'}"></span>`}</button>`;
const ring = v => `<div class="ring"><svg viewBox="0 0 100 100"><circle class="trk" cx="50" cy="50" r="42" pathLength="100"/><circle class="val" cx="50" cy="50" r="42" pathLength="100" style="stroke-dasharray:${v * .75} 100"/></svg><div class="c"><div class="n">${v}<small>%</small></div><div class="l">процессор</div></div></div>`;
const bar = (k, l, v) => `<div class="bar k-${k}"><span class="lb">${l}</span><div class="tr"><i style="width:${v}%"></i></div><span class="v">${v} %</span></div>`;
const server = (x, n) => `<button class="scard" data-a="item:server:${n}"><div class="top"><span class="scode">${x.c}</span><span class="nm">${esc(x.n)}</span>${x.file ? `<span class="lockb" data-new title="Из файла rynda.yml">${i('lock')}</span>` : ''}<span class="sd"></span></div><div class="mid">${ring(x.cpu)}<div class="bars">${bar('ram', 'Память', x.ram)}${bar('disk', 'Диск', x.disk)}${bar('swap', 'Подкачка', x.swap)}</div></div><div class="chips"><span class="chip">${i('clock')}${x.up}</span><span class="chip">${i('bolt')}${x.load}</span><span class="chip ok">${i('check')}Всё в порядке</span></div></button>`;
function home(phone) {
  const sv = S.items.server, n = S.items.site.length + S.items.port.length + S.items.link.length;
  const hero = `<div class="hero" style="flex:1"><div class="big">${sv.length}<small>/${sv.length}</small></div><div class="tx">серверов в сети<span>Всё спокойно</span><div class="dots">${sv.map(() => '<i></i>').join('')}</div></div></div>`;
  const tile = (c, ic, v, l, tab) => `<button class="tile ${c}" data-a="tab:${tab}"><span class="ti">${i(ic)}</span><span class="tv">${v}</span><span class="tl">${l}</span><span class="go">${i('chev')}</span></button>`;
  const tiles = `<div class="tiles">${tile('t1', 'hist', 3, 'инцидента за неделю', 'hist')}${tile('t2', 'lock', '40<small> д</small>', 'до ближайшего сертификата', 'site')}${tile('t3', 'bell', 0, 'активных алертов', 'alerts')}${tile('t4', 'globe', n, 'сайтов и админок', 'site')}</div>`;
  const cards = `<div class="grid">${sv.map(server).join('')}</div>`;
  return phone ? `<div style="display:flex;margin:14px 0">${hero}</div>${cards}<div class="sec"><h2>Быстрый доступ</h2></div>${tiles}` : `<div class="bento"><div style="display:flex">${hero}</div>${tiles}</div>${cards}`;
}
/* Каталог как в 1.1: поиск, группы, буква вместо значка. Порты - новая группа */
function catalog() {
  const G = [['site','Сайты'],['port','Порты и адреса'],['link','Ссылки']].filter(([k]) => S.items[k].length), all = G.reduce((a, [k]) => a + S.items[k].length, 0);
  const chip = (k, t, n) => `<button class="fc ${S.cat === k ? 'on' : ''}" ${k === 'port' ? 'data-new' : ''} data-a="set:cat:${k}">${t} <b>${n}</b></button>`;
  const line = (k, x, n) => `<button class="lk" data-a="item:${k}:${n}"><span class="lf">${k === 'port' ? i('port') : esc(x.n[0].toUpperCase())}</span><span class="lm"><span class="lt">${esc(x.n)}</span><span class="ld" style="display:block">${esc(x.d)}</span></span>${x.file ? `<span class="lockb" data-new title="Из файла rynda.yml">${i('lock')}</span>` : ''}<span class="st ${k === 'link' ? 'nul' : x.bad ? 'down' : 'ok'}"></span><span class="ex">${i('ext')}</span></button>`;
  return `<div class="search">${i('search')}<input placeholder="Название, адрес или метка"></div><div class="fchips">${chip('all', 'Все', all)}${G.map(([k, t]) => chip(k, t, S.items[k].length)).join('')}</div>
    <div class="legend"><span><i class="st ok"></i>открывается</span><span><i class="st down"></i>не отвечает</span><span><i class="st nul"></i>не проверяется</span></div>${G.filter(([k]) => S.cat === 'all' || S.cat === k).map(([k, t]) => `<div class="gh">${t} <b>${S.items[k].length}</b></div><div class="lrows">${S.items[k].map((x, n) => line(k, x, n)).join('')}</div>`).join('')}`;
}
const list = k => `<div class="lrows">${S.items[k].map((x, n) => row(k, x, n)).join('')}</div>`;
function screen(phone) {
  const t = S.items, all = Object.values(t).flat().length;
  if (S.tab === 'settings') return settings(phone);
  if (S.open && S.tab === 'db') return dbPage(phone);
  if (S.tab === 'server') return all === 0 ? head('Серверы', 'пока пусто', phone, false) + hello('Что будем наблюдать?', 'Добавьте первый сайт, сервер или базу. Через минуту здесь появится состояние, а при сбое придёт уведомление.')
    : head('Серверы', t.server.length ? count(t.server.length, 'сервер', 'сервера', 'серверов') + ' в сети' : 'серверов пока нет', phone) + (t.server.length ? home(phone) : hello('Серверов пока нет', 'Понадобится одна команда на самом сервере, приложение её покажет.', 'server'));
  if (S.tab === 'site') return head('Сайты и админки', t.site.length + t.port.length + t.link.length ? `${count(t.site.length, 'сайт', 'сайта', 'сайтов')}, ${count(t.port.length, 'порт', 'порта', 'портов')}, ${count(t.link.length, 'ссылка', 'ссылки', 'ссылок')}` : 'пока пусто', phone)
    + (t.site.length + t.port.length + t.link.length ? catalog() : hello('Сайтов пока нет', 'Хватит одного адреса, остальное Rynda узнает сама.', 'site'));
  if (S.tab === 'db') return head('Базы', t.db.length ? count(t.db.length, 'база', 'базы', 'баз') + ', все отвечают' : 'пока пусто', phone) + (t.db.length ? `<div style="height:12px"></div>${list('db')}` : hello('Баз пока нет', 'Rynda подключается только для чтения и раз в минуту проверяет, отвечает ли база.', 'db'));
  return head({ alerts:'Алерты', hist:'История', svc:'Сервисы' }[S.tab], 'в этом макете без изменений', phone, false) + `<div class="hello">${mark}<h2>Как в 1.1</h2><p>Этот раздел в 2.0 остаётся прежним.</p></div>`;
}
function dbPage(phone) {
  const x = S.items.db[S.open.n]; if (!x) { S.open = null; return screen(phone); }
  return `<button class="back" data-a="closeitem">${i('back')}Базы</button>${head(esc(x.n), esc(x.d), phone, false)}
  <div class="cards" style="margin-top:12px"><div class="card"><div class="t">Состояние</div><div class="b" style="color:var(--ter)">Отвечает</div></div><div class="card"><div class="t">Время ответа</div><div class="b">${x.v}</div></div>
  <div class="card"><div class="t">Соединения</div><div class="b">${x.con} <small>из ${x.max}</small></div><div class="meter"><i style="width:${x.con / x.max * 100}%"></i></div></div><div class="card"><div class="t">Размер</div><div class="b">${x.size}</div></div></div>
  <div class="graph"><div class="card" style="padding:0;background:none"><div class="t">Время ответа за сутки</div></div><svg viewBox="0 0 400 120" preserveAspectRatio="none"><path d="M0 84C30 80 50 88 80 78S130 60 160 72 210 90 240 70 290 30 310 52 350 80 400 66V120H0Z" fill="var(--pri-c)" opacity=".7"/><path d="M0 84C30 80 50 88 80 78S130 60 160 72 210 90 240 70 290 30 310 52 350 80 400 66" fill="none" stroke="var(--pri)" stroke-width="2.5" vector-effect="non-scaling-stroke"/></svg></div>
  <div class="opt" style="margin-top:10px"><div><b>Предупреждать</b><span>не отвечает 2 минуты · занято больше 80 % соединений</span></div><button class="abtn soft" data-a="say:В приложении откроются пороги этой базы">Изменить</button></div>
  ${x.file ? `<div class="opt"><div><b>Запись из файла</b><span>Меняется в /etc/rynda/rynda.yml на сервере, здесь только просмотр</span></div><span class="lockb" style="font-size:20px">${i('lock')}</span></div>` : `<button class="abtn soft" data-a="del:db:${S.open.n}">${i('trash')}Убрать из Rynda</button>`}`;
}
function settings(phone) {
  return head('Настройки', 'новое в 2.0', phone, false) + `<div style="height:14px"></div>
  <div class="opt"><div><b>Язык</b><span>Language</span></div>${two('lang', [['ru','Русский'],['en','English']])}</div>
  <div class="opt"><div><b>Сервер Rynda</b><span>rynda.example.org · 2.0.0</span></div><button class="abtn soft" data-a="set:scene:join">Сменить</button></div>
  <div class="opt"><div><b>Prometheus</b><span>${S.prom === 'far' ? 'prometheus.example.org, на другом сервере' : S.prom === 'own' ? 'свой, на том же сервере' : 'поставлен вместе с Rynda'} · на связи · 3 сервера, 12 сайтов</span></div><button class="abtn soft" data-a="say:Связь есть, последний ответ 4 секунды назад">Проверить</button></div>
  <div class="opt"><div><b>Уведомления на телефон</b><span>${S.relay === 'on' ? 'через сервис Rynda, текст зашифрован' : 'только пока приложение открыто'}</span></div>${two('relay', [['on','Вкл'],['off','Выкл']])}</div>
  <div class="opt"><div><b>Настройка файлом</b><span>Выгрузить всё добавленное в rynda.yml, чтобы перенести на другой сервер или хранить в git. Пароли в файл не попадают</span></div><button class="abtn soft" data-a="say:Файл rynda.yml сохранён">Выгрузить</button></div>`;
}

// ---------- подключение ----------
function join(phone) {
  if (S.join === 'scan') return `<div class="join">${`<div class="cam2">${qr}</div>`}<h2>Наведите на код</h2><p>Он в конце установки, в терминале сервера. Другой код: команда rynda-setup code.</p><button class="abtn big soft" data-a="join:code">Ввести код руками</button></div>`;
  if (S.join === 'code') return `<div class="join">${mark}<h2>Код подключения</h2><p>Адрес сервера и его сертификат уже внутри кода.</p><label class="f"><input value="RY-4K7M-92XD" style="text-align:center;font-family:var(--disp);letter-spacing:.06em"></label><button class="abtn big" data-a="join:pass">Подключить</button></div>`;
  if (S.join === 'pass') return `<div class="join">${mark}<h2>Сервер найден</h2><p>rynda.example.org, версия 2.0.0. Придумайте пароль, он понадобится на других устройствах.</p><label class="f"><span>Пароль</span><input type="password" value="0123456789ab"></label><label class="f"><span>Ещё раз</span><input type="password" value="0123456789ab"></label><button class="abtn big" data-a="set:scene:empty">Готово</button></div>`;
  return `<div class="join">${mark}<h2>Rynda</h2><p>Следит за вашими серверами, сайтами и базами и пишет, когда что-то сломалось.</p>${phone ? `<button class="abtn big" data-a="join:scan">${i('qr')}Сканировать код</button><button class="abtn big soft" data-a="join:code">Ввести код</button>` : `<button class="abtn big" data-a="join:code">Подключить свой сервер</button>`}<button class="abtn big soft" data-a="set:scene:full">Посмотреть демо</button><p style="margin:10px 0 0;font-size:13px">Сервера Rynda ещё нет? <b style="color:var(--pri);cursor:pointer" data-a="set:scene:install">Как поставить</b></p></div>`;
}

// ---------- "Добавить" ----------
const field = (key, label, ph, small, type) => `<label class="f"><span>${label}</span><input data-k="${key}" type="${type || 'text'}" placeholder="${ph || ''}" value="${esc(S.sheet.v[key])}">${small ? `<small>${small}</small>` : ''}</label>`;
const code = (t, say) => `<div class="code">${esc(t)}<button class="cp" data-a="copy:${say || ''}">${i('copy')}Скопировать</button></div>`;
const num = (n, t) => `<div class="n"><i>${n}</i>${t}</div>`;
function sheet(phone) {
  const s = S.sheet, title = s.kind ? { site:'Новый сайт', server:'Новый сервер', db:'Новая база данных', port:'Порт или адрес', link:'Новая ссылка' }[s.kind] : 'Что добавить?';
  if (!s.kind) return `<div class="veil" data-a="veil"><div class="sheet"><div class="shead"><h2>${title}</h2><button class="ibtn" data-a="close">${i('x')}</button></div><div class="sbody" style="padding-bottom:24px"><div class="kinds ${phone ? '' : 'five'}">${KINDS.map(([k, ic, t, d]) => `<button class="kind ${TINT[k]}" data-a="kind:${k}"><span class="ki">${i(ic)}</span><span><b>${t}</b><span>${d}</span></span></button>`).join('')}</div></div></div></div>`;
  const body = { site:siteForm, server:serverForm, db:dbForm, port:portForm, link:linkForm }[s.kind](), done = s.check && !s.check.run && s.check.ok;
  const foot = s.kind === 'link' ? `<button class="abtn" data-a="save">Добавить</button>` : done ? `<button class="abtn soft" data-a="check">Проверить ещё раз</button><button class="abtn" data-a="save">Добавить</button>` : `<button class="abtn" data-a="check" ${s.check?.run ? 'disabled' : ''}>${s.check?.run ? 'Проверяю' : 'Проверить'}</button>`;
  return `<div class="veil" data-a="veil"><div class="sheet"><div class="shead"><button class="ibtn" data-a="add">${i('back')}</button><h2>${title}</h2><button class="ibtn" data-a="close">${i('x')}</button></div><div class="sbody">${body}${checks()}</div><div class="sfoot">${foot}</div></div></div>`;
}
const siteForm = () => field('d', 'Адрес сайта', 'example.org', 'Можно без https') + (S.sheet.check?.ok ? field('n', 'Название', '', 'Взято со страницы, можно поменять') : '') + `<details class="more"><summary>${i('chev')}Ещё</summary><div><div class="half">${field('code', 'Ждать код ответа', '200')}${field('every', 'Проверять раз в', '1 минуту')}</div>${field('word', 'Слово на странице', 'необязательно', 'Если слово пропало, сайт считается сломанным')}</div></details>`;
const serverForm = () => num(1, 'Как назвать') + field('n', 'Название', 'Домашний сервер') + num(2, 'Выполните на этом сервере') + `<p class="note">Ставится небольшая служба, она отдаёт загрузку процессора, память и диск. Порт открывается только для вашей Rynda.</p>` + code('sudo apt install prometheus-node-exporter\nsudo ufw allow from 192.168.1.5 to any port 9100') + num(3, 'Адрес сервера') + field('d', 'Адрес', '192.168.1.10');
function dbForm() {
  const s = S.sheet, t = DB[s.v.t];
  return num(1, 'Какая база') + `<div class="types">${Object.entries(DB).map(([k, d]) => `<button class="ty ${s.v.t === k ? 'on' : ''}" data-a="type:${k}">${d.name}</button>`).join('')}<span class="ty soon" style="display:inline-flex;align-items:center">MongoDB, потом</span><span class="ty soon" style="display:inline-flex;align-items:center">SQL Server, потом</span></div>`
    + num(2, 'Создайте пользователя для Rynda') + `<p class="note">${t.where}. Он видит состояние базы, но не может менять данные. Пароль уже придуман и подставлен ниже.</p>` + code(t.cmd)
    + num(3, 'Где база') + `<div class="two">${field('h', 'Адрес', '192.168.1.5')}${field('p', 'Порт', t.port)}</div><div class="half">${field('u', 'Имя', 'rynda')}${field('w', 'Пароль', '', '', 'password')}</div>` + field('n', 'Название', 'Основная');
}
const portForm = () => `<div class="types" style="margin-bottom:12px">${[['SSH',22],['Почта',993],['Minecraft',25565]].map(([n, p]) => `<button class="ty ${+S.sheet.v.p === p ? 'on' : ''}" data-a="preset:${n}:${p}">${n}</button>`).join('')}</div><div class="two">${field('h', 'Адрес', '192.168.1.5')}${field('p', 'Порт', '22')}</div>` + field('n', 'Название', 'SSH домашнего сервера');
const linkForm = () => field('d', 'Адрес', 'hosting.example.com') + field('n', 'Название', 'Панель провайдера') + `<p class="note">Ссылка просто открывается из каталога. Rynda её не проверяет и не присылает уведомлений.</p>`;

function plan() {
  const s = S.sheet, v = s.v, f = S.fail, t = DB[v.t], host = v.h || v.d || '192.168.1.5';
  const closed = (p, why) => ['bad', `Порт ${p} не отвечает`, why];
  if (s.kind === 'site') return f === 'port' ? [['ok','Адрес найден'],['bad','Сайт не отвечает','Адрес есть, но страница не открылась за 10 секунд. Проверьте, что веб-сервер запущен и порт 443 открыт.']] : [['ok','Адрес найден'],['ok','Страница открылась за 142 мс'],['ok','Сертификат действует до 14 марта 2027']];
  if (s.kind === 'server') return f === 'port' ? [['ok',`${host} в сети`], closed(9100, 'Сервер в сети, но служба молчит. Выполните команду из шага 2 ещё раз.')] : [['ok',`${host} в сети`],['ok','Служба отвечает'],['ok','Вижу 4 ядра, 8 ГБ памяти, диск 120 ГБ']];
  if (s.kind === 'port') return f === 'port' ? [closed(v.p || 22, 'По этому адресу никто не слушает, или порт закрыт файрволом.')] : [['ok',`Порт ${v.p || 22} отвечает за 3 мс`]];
  const first = ['ok', `Порт ${v.p || t.port} отвечает`];
  if (f === 'port') return [closed(v.p || t.port, `База принимает подключения только со своего сервера. Проверьте ${t.listen} и файрвол: Rynda подключается с 192.168.1.5.`)];
  if (f === 'pass') return [first, ['bad','Имя или пароль не подошли','Сервер ответил, но не пустил. Выполните команду из шага 2: в ней тот же пароль, что в форме.']];
  if (f === 'rights') return [first, ['ok','Имя и пароль подошли'], ['part','Не хватает прав, размер не виден', `Добавить можно и так. Чтобы видеть всё, выполните: ${t.fix}`]];
  return [first, ['ok','Имя и пароль подошли'], ['ok','Прав хватает, менять данные Rynda не может']];
}
function checks() {
  const c = S.sheet.check; if (!c) return '';
  return `<div class="chk">${c.list.map((x, n) => n < c.at ? `<div class="ck ${x[0]}"><span class="d">${i(x[0] === 'ok' ? 'check' : x[0] === 'bad' ? 'x' : 'warn')}</span><div>${x[1]}${x[2] ? `<p>${x[2]}</p>` : ''}</div></div>` : n === c.at ? `<div class="ck run"><span class="d">${i('spin')}</span><div>Проверяю</div></div>` : '').join('')}</div>`;
}

// ---------- действия ----------
const DEF = { site:{d:'',n:'',code:'',every:'',word:''}, server:{n:'',d:''}, db:{t:'pg',h:'',p:'',u:'rynda',w:PASS,n:''}, port:{h:'',p:'',n:''}, link:{d:'',n:''} };
const A = {
  set(k, v) { S[k] = v; if (k === 'scene') { stop(); S.sheet = S.open = null; S.join = 'start'; S.tab = 'server'; S.items = v === 'full' ? full() : none(); } if (k === 'fail' && S.sheet) S.sheet.check = null; },
  tab(k) { S.tab = k; S.sheet = S.open = null; }, add() { stop(); S.sheet = { v:{} }; }, close() { stop(); S.sheet = null; }, join(v) { S.join = v; },
  kind(k) { stop(); S.sheet = { kind:k, v:{ ...DEF[k] } }; }, type(t) { S.sheet.v.t = t; S.sheet.v.p = ''; S.sheet.check = null; },
  preset(n, p) { S.sheet.v.p = p; if (!S.sheet.v.n) S.sheet.v.n = n; },
  check() { stop(); const s = S.sheet, list = plan(); s.check = { list, at:0, run:true, ok:false };
    const go = () => { if (S.sheet !== s) return; s.check.at++; if (s.check.at >= list.length) { s.check.run = false; s.check.ok = list.every(x => x[0] !== 'bad'); if (s.kind === 'site' && s.check.ok && !s.v.n) s.v.n = 'Мой сайт'; } else later(go, 650); render(true); }; later(go, 700); },
  save() { const { kind:k, v } = S.sheet, p = v.p || (k === 'db' ? DB[v.t].port : 22), h = v.h || '192.168.1.5';
    const x = k === 'db' ? { n:v.n || 'Основная', d:`${DB[v.t].name} · ${h}:${p}`, t:v.t, v:'4 мс', con:18, max:100, size:'2,4 ГБ' } : k === 'port' ? { n:v.n || 'SSH', d:`${h}:${p}`, v:'отвечает' }
      : { n:v.n || { site:'Мой сайт', server:'Домашний сервер', link:'Панель провайдера' }[k], d:v.d || { site:'example.org', server:'192.168.1.10', link:'hosting.example.com' }[k], c:'HOME', cpu:12, ram:58, disk:41, swap:4, up:'54 д', load:'0,31' };
    S.items[k].push(x); S.sheet = null; S.open = null; S.tab = k === 'port' || k === 'link' ? 'site' : k; A.say('Добавлено. Графики появятся через минуту'); },
  item(k, n) { const x = S.items[k][n]; if (k === 'db') S.open = { n:+n }; else if (x.file) A.say('Запись из файла rynda.yml, меняется на сервере'); else A.say(k === 'link' ? 'Откроется в браузере' : 'Откроется страница с графиками, как в 1.1'); },
  closeitem() { S.open = null; }, del(k, n) { S.items[k].splice(n, 1); S.open = null; A.say('Убрано. Сама база не тронута'); },
  copy() { A.say('Скопировано'); }, say(t) { S.toast = t; clearTimeout(A.t); A.t = setTimeout(() => { S.toast = null; render(true); }, 2400); },
};
document.addEventListener('click', e => {
  const b = e.target.closest('[data-a]'); if (!b) return;
  if (b.dataset.a === 'veil') { if (e.target === b) { A.close(); render(); } return; }
  const [f, ...args] = b.dataset.a.split(':'); A[f](...args); render(f === 'copy' || f === 'say' || f === 'check' || f === 'type' || f === 'preset');
});
/* Телефон и окно показывают одно и то же: ввод в одном сразу виден в другом */
document.addEventListener('input', e => { const k = e.target.dataset.k; if (!k) return; S.sheet.v[k] = e.target.value; document.querySelectorAll(`[data-k="${k}"]`).forEach(x => { if (x !== e.target) x.value = e.target.value; }); });

function render(keep) {
  const at = keep ? [...document.querySelectorAll('.sbody,.scroll')].map(x => x.scrollTop) : [];
  const opened = keep ? [...document.querySelectorAll('.more')].map(x => x.open) : [];
  document.documentElement.dataset.theme = S.theme; document.body.classList.toggle('mark-new', S.mark === 'on' && S.scene === 'full'); S.cat = S.items[S.cat]?.length ? S.cat : 'all'; toolbar();
  document.getElementById('stage').innerHTML = S.scene === 'install' ? terminal() : `<div class="devwrap"><div class="cap">Телефон</div><div class="phone"><div class="cam"></div><div class="scr"><div class="sbar"><span>14:20</span><span class="ico"><span class="bat"></span></span></div>${app(true)}</div></div></div>
    <div class="devwrap"><div class="cap">Компьютер</div><div class="win" style="margin-top:0"><div class="tbar"><div class="l">Rynda</div><div class="wb"><i></i><i></i><i></i></div></div>${app(false)}</div></div>`;
  if (keep) {
    document.querySelectorAll('.more').forEach((x, n) => x.open = opened[n]);
    document.querySelectorAll('.veil,.sheet').forEach(x => x.style.animation = 'none');
    document.querySelectorAll('.sbody,.scroll').forEach((x, n) => x.scrollTop = at[n] ?? 0);
    if (S.sheet?.check) document.querySelectorAll('.chk').forEach(x => x.scrollIntoView({ block:'nearest' }));
  }
  fit();
}
function fit() { const st = document.getElementById('stage'), w = S.scene === 'install' ? 1340 : 1524, k = Math.min(1, innerWidth / w, Math.max(.6, (innerHeight - 92) / 880)); st.style.zoom = innerWidth < 700 ? 1 : k; st.style.flexWrap = innerWidth < 700 ? 'wrap' : ''; }
addEventListener('resize', fit);
if (S.scene === 'full') S.items = full();
if (q.get('tab')) S.tab = q.get('tab');
render();
