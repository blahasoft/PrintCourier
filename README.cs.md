# PrintCourier

[English](README.md)

Malý tiskový agent pro Windows a Linux. Tiskne štítky (ZPL) a soubory PDF **bez dialogu tisku** na tiskárnách počítače, na kterém
běží:

- **z webové stránky** otevřené na stejném počítači, s malou knihovnou v JavaScriptu,
- **z vašeho serveru** kdekoli na internetu: agent se k němu připojuje sám ven, ve firewallu není potřeba nic otevírat.

Stránka i server se dozvědí, **co se opravdu stalo**:

- stav každé tiskárny: offline, pozastavená a u síťových Zeber i došlé štítky, otevřená hlava nebo došlá páska,
- tisk je potvrzený, až když tiskárna úlohu převezme, ne když je úloha ve frontě,
- když tiskárna není připravená, agent netiskne, úlohu z fronty odebere a řekne to. Štítek pak za hodinu nevyjede sám.

Zdarma i pro firmy, bez účtu a bez kupování certifikátu.

> **Stav projektu:** nový. Vyzkoušený na Windows a Ubuntu 24.04 se simulovanými tiskárnami (emulátory ZPL, CUPS). Na skutečné
> tiskárně štítků zatím nezkoušený, [zkušenosti](https://github.com/blahasoft/PrintCourier/issues) jsou vítané.

## Instalace

Stáhněte si ho z [Releases](https://github.com/blahasoft/PrintCourier/releases/latest).

**Windows 10 (1809) a novější, 64bitové:** spusťte `PrintCourier.exe`. Nainstaluje se pro přihlášeného uživatele, bez práv správce,
a ukáže ikonu vedle hodin. Aktualizuje se sám. Na víc počítačů ho nasadíte příkazem
`PrintCourier.exe --pair https://vas-server KÓD`.

**Linux (x64, arm64) s CUPS:**

- Ubuntu, Debian: `sudo apt install ./printcourier_2.0.0_amd64.deb`, potom spusťte PrintCourier z nabídky aplikací.
- Ostatní: rozbalte `.tar.gz` a spusťte `./install.sh` (pro přihlášeného uživatele, bez práv správce).
- Počítač bez obrazovky: `printcourier pair https://vas-server KÓD`, potom
  `systemctl --user enable --now printcourier` a `loginctl enable-linger`.

GNOME ukazuje ikony vedle hodin jen s rozšířením AppIndicator (Ubuntu ho má). Bez něj spusťte PrintCourier znovu a otevře se jeho
okno. Na novou verzi agent upozorní, nainstalujete si ji sami. Všechny příkazy: `printcourier --help`.

macOS je v plánu.

**Vyzkoušení:** v nabídce ikony zvolte *Zkušební tisk z prohlížeče*.

## Tisk z webové stránky

Zkopírujte si na web [`printcourier.js`](src/PrintCourier.Core/Web/printcourier.js).

```html
<script type="module">
import { connect } from './printcourier.js';

const agent = await connect();            // poprvé se agent zeptá uživatele, jestli web smí tisknout
console.log(agent.printers);              // [{ name, driver, port, default, status: { code, text } }]

try {
  await agent.print({ printer: 'Zebra', format: 'zpl', data: '^XA^CF0,40^FO40,40^FDAhoj^FS^XZ' });
  await agent.print({ printer: 'Zebra', format: 'pdf', data: await (await fetch('stitek.pdf')).blob() });
} catch (error) {
  // error.message je text pro uživatele; error.notReady = nic se nevytisklo, tisk jde bez obav zopakovat
}
</script>
```

Stránka musí být na `https` (nebo na stejném počítači). Chrome se navíc jednou zeptá, jestli web smí přistupovat k zařízením
v místní síti.

## Tisk ze serveru

Server potřebuje jednu adresu HTTP pro spárování a jeden WebSocket. [`samples/SampleServer`](samples/SampleServer/Program.cs) to
zvládne v jednom souboru C#; [protokol](docs/protocol.md) (anglicky) je krátký JSON, takže jde použít jakýkoli jazyk.

```
dotnet run --project samples/SampleServer
```

Otevřete http://localhost:5080, vytvořte kód a v PrintCourieru zadejte adresu a kód.

## Co je dobré vědět

- **PDF** vykreslí ovladač na papír nastavený v předvolbách tiskárny. Nastavte tam velikost svých štítků.
- **ZPL** potřebuje tiskárnu, která mu rozumí. Ve Windows jde přes frontu tiskárny beze změny. Na Linuxu jde na síťovou tiskárnu
  (fronta s adresou `socket://`) přímo, na tiskárnu USB přes frontu.
- Co tiskárna hlásí sama o sobě (došlé štítky, otevřená hlava…), je známé jen u Zeber v síti na portu RAW (obvykle 9100).
  U ostatních ví agent to, co ví systém.
- „Vytištěno“ znamená, že tiskárna převzala data. Štítek, který se potom zasekne, agent nevidí.
- Počítač, kde je najednou přihlášeno víc uživatelů (terminálový server): místní rozhraní pro webové stránky je pro všechny
  společné, proto ho tam nepoužívejte.

## Bezpečnost

- Místní rozhraní poslouchá jen na `127.0.0.1`. Web může tisknout, až když to uživatel myší povolí v okně agenta. Odpověď si agent
  pamatuje a v nabídce ji jde vzít zpět, tím se web i odpojí.
- **Povolený web a spárovaný server můžou vytisknout cokoli na kterékoli tiskárně počítače** a vidí jeho název a názvy, ovladače,
  adresy a stav tiskáren. Povolujte jen to, čemu věříte. Příkazy kancelářských tiskáren (PJL, PostScript) agent odmítne.
- Programy na stejném počítači můžou tisknout bez ptaní. Mohly by i bez PrintCourieru.
- Se serverem mluví agent jen přes `https`. Klíč ze spárování je ve Windows zašifrovaný pro přihlášeného uživatele, na Linuxu ho
  smí číst jen uživatel sám.
- V logu jsou názvy tiskáren a webů, nikdy obsah štítků.
- Nikomu dalšímu agent nic neposílá. Jednou denně se zeptá GitHubu na poslední verzi; vypne to proměnná prostředí
  `PRINTCOURIER_NO_UPDATES=1`. Ve Windows nainstaluje jen aktualizaci podepsanou stejným vydavatelem.
- Našli jste bezpečnostní chybu? Nahlaste ji prosím soukromě, postup je v [SECURITY.md](SECURITY.md).

## Kontakt

Dotazy, pomoc s připojením vašeho softwaru nebo jiné licenční podmínky: [info@blahasoft.cz](mailto:info@blahasoft.cz). Potíže
a nápady, které se hodí i ostatním, patří do [Issues](https://github.com/blahasoft/PrintCourier/issues).

## Sestavení

[.NET 10 SDK](https://dotnet.microsoft.com/download) ve Windows nebo na Linuxu.

```
dotnet build PrintCourier.slnx
dotnet test tests/PrintCourier.Tests
```

Co je ve které složce, ukazuje tabulka v [anglickém README](README.md#build).

## Licence

© 2026 Jan Bláha (BlahaSoft). Kód je veřejný, ale nejde o open source licenci:

- **Smíte** PrintCourier používat zdarma i ve firmě, připojit k němu vlastní software, instalovat ho svým zákazníkům, číst a měnit
  kód.
- **Nesmíte** z něj udělat konkurenční produkt, například jiného tiskového agenta nebo tiskovou službu. Pokud to potřebujete,
  napište na [info@blahasoft.cz](mailto:info@blahasoft.cz).
- Knihovna pro webové stránky a ukázkový server mají licenci MIT, zkopírujte si je, kam potřebujete.

Přesné podmínky jsou v [LICENSE.md](LICENSE.md) (anglicky, PolyForm Shield 1.0.0 s dodatečným svolením).
[Software třetích stran](THIRD-PARTY-NOTICES.md).
Zebra a ZPL jsou ochranné známky společnosti Zebra Technologies, tento projekt s ní nijak nesouvisí.
