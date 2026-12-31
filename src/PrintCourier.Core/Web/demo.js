import { connect, PORTS } from '/printcourier.js';

const texts = {
  en: {
    printer: 'Printer', driver: 'Driver', status: 'Status', format: 'Format', file: 'PDF file', print: 'Print',
    library: 'Your own page prints the same way, with this library:', connecting: 'Connecting to the agent…',
    connected: a => `Connected to version ${a.version} on computer ${a.computer}.`, closed: 'The agent disconnected. Reload the page.',
    ready: 'ready', isDefault: ' (default)', choose: 'Choose a PDF file.', printing: 'Printing…', done: 'Printed: the printer has taken the job over.',
    noAgent: 'The agent is not running on this computer.',
  },
  cs: {
    printer: 'Tiskárna', driver: 'Ovladač', status: 'Stav', format: 'Formát', file: 'Soubor PDF', print: 'Vytisknout',
    library: 'Vlastní stránka tiskne stejně, s touto knihovnou:', connecting: 'Připojuji k agentovi…',
    connected: a => `Připojeno k verzi ${a.version} na počítači ${a.computer}.`, closed: 'Agent se odpojil. Obnovte stránku.',
    ready: 'připravená', isDefault: ' (výchozí)', choose: 'Vyberte soubor PDF.', printing: 'Tisknu…', done: 'Vytištěno: tiskárna úlohu převzala.',
    noAgent: 'Agent na tomto počítači neběží.',
  },
};
const language = /^(cs|sk)/.test(navigator.language) ? 'cs' : 'en';
const t = texts[language];
document.documentElement.lang = language;
document.querySelectorAll('[data-t]').forEach(e => { e.textContent = t[e.dataset.t]; });

const $ = id => document.getElementById(id);
const show = (element, text, kind = '') => { element.textContent = text; element.className = kind; };

function showPrinters(printers) {
  const chosen = $('printer').value;
  $('printers').replaceChildren(...printers.map(p => {
    const row = document.createElement('tr');
    const ready = p.status?.code === 'ready';
    for (const text of [p.name + (p.default ? t.isDefault : ''), p.driver ?? '', ready ? t.ready : p.status?.text ?? p.status?.code ?? '']) {
      row.append(Object.assign(document.createElement('td'), { textContent: text }));
    }
    if (p.status && !ready) {
      row.lastChild.className = 'bad';
    }
    return row;
  }));
  $('printer').replaceChildren(...printers.map(p => new Option(p.name, p.name, false, chosen ? p.name === chosen : p.default)));
}

$('format').addEventListener('change', () => {
  $('zpl').hidden = $('format').value !== 'zpl';
  $('pdf').hidden = $('format').value !== 'pdf';
});

show($('state'), t.connecting);
try {
  const own = Number(location.port);
  const agent = await connect({ ports: [own, ...PORTS.filter(p => p !== own)] });
  show($('state'), t.connected(agent));
  showPrinters(agent.printers);
  agent.addEventListener('printers', e => showPrinters(e.detail));
  agent.addEventListener('close', () => show($('state'), t.closed, 'bad'));
  $('form').addEventListener('submit', async e => {
    e.preventDefault();
    const format = $('format').value;
    const data = format === 'zpl' ? $('text').value : $('file').files[0];
    if (!data) {
      show($('result'), t.choose, 'bad');
      return;
    }
    show($('result'), t.printing);
    try {
      await agent.print({ printer: $('printer').value, format, data, title: 'PrintCourier demo' });
      show($('result'), t.done, 'good');
    } catch (error) {
      show($('result'), error.message, 'bad');
    }
  });
} catch {
  show($('state'), t.noAgent, 'bad');
}
