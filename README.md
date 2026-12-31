# PrintCourier

[Česky](README.cs.md)

A small print agent for Windows and Linux. It prints labels (ZPL) and PDF files **without a print dialog**, on the printers of the
computer it runs on:

- **from a web page** open on the same computer, with a small JavaScript library,
- **from your server**, anywhere on the internet: the agent connects out to it, so nothing has to be opened in the firewall.

It tells the page or the server **what really happened**:

- the status of every printer: offline, paused, and for network Zebra printers also out of labels, open head, out of ribbon,
- a job is confirmed when the printer takes it over, not when it is put in the queue,
- when the printer is not ready, the agent does not print, removes the job from the queue and says so. The label does not come
  out by itself an hour later.

Free, also for companies. No account and no certificate to buy.

> **State of the project:** new. Tested on Windows and Ubuntu 24.04 with simulated printers (ZPL emulators, CUPS). It has not
> been tried with a real label printer yet; [reports](https://github.com/blahasoft/PrintCourier/issues) are welcome.

## Install

Download it from [Releases](https://github.com/blahasoft/PrintCourier/releases/latest).

**Windows 10 (1809) or later, 64-bit:** run `PrintCourier.exe`. It installs itself for the current user, without administrator
rights, and shows an icon next to the clock. It updates itself. To set up more computers, run
`PrintCourier.exe --pair https://your-server CODE`.

**Linux (x64, arm64) with CUPS:**

- Ubuntu, Debian: `sudo apt install ./printcourier_2.0.0_amd64.deb`, then start PrintCourier from the menu of applications.
- Others: unpack the `.tar.gz` and run `./install.sh` (for the current user, without root).
- A computer without a screen: `printcourier pair https://your-server CODE`, then
  `systemctl --user enable --now printcourier` and `loginctl enable-linger`.

GNOME shows tray icons only with the AppIndicator extension (Ubuntu has it). Without it, start PrintCourier again and its window
opens. The agent tells you about a new version, you install it yourself. All commands: `printcourier --help`.

macOS is planned.

**Try it:** choose *Test print from the browser* in the menu of the icon.

## Print from a web page

Copy [`printcourier.js`](src/PrintCourier.Core/Web/printcourier.js) to your site.

```html
<script type="module">
import { connect } from './printcourier.js';

const agent = await connect();            // the first time, the agent asks the user to allow your site
console.log(agent.printers);              // [{ name, driver, port, default, status: { code, text } }]

try {
  await agent.print({ printer: 'Zebra', format: 'zpl', data: '^XA^CF0,40^FO40,40^FDHello^FS^XZ' });
  await agent.print({ printer: 'Zebra', format: 'pdf', data: await (await fetch('label.pdf')).blob() });
} catch (error) {
  // error.message is for people; error.notReady = nothing was printed, it is safe to try again
}
</script>
```

The page has to be on `https` (or on the same computer). Chrome also asks the user once whether the site may access devices on
the local network.

## Print from a server

Your server needs one HTTP endpoint for pairing and one WebSocket. [`samples/SampleServer`](samples/SampleServer/Program.cs) does it
in one file of C#; [the protocol](docs/protocol.md) is short JSON, so any language will do.

```
dotnet run --project samples/SampleServer
```

Open http://localhost:5080, create a code, and type the address and the code in PrintCourier.

## Good to know

- **PDF** is rendered by the driver on the paper set in the preferences of the printer. Set the size of your labels there.
- **ZPL** needs a printer that understands it. On Windows it goes through the queue of the printer as raw data. On Linux it goes
  straight to a network printer (queue with a `socket://` address), or through the queue to a USB printer.
- What the printer says about itself (out of labels, open head…) is known only for Zebra printers on the network, on the raw port
  (usually 9100). For the others the agent knows what the system knows.
- "Printed" means that the printer has taken the data. The agent does not see a label that jams afterwards.
- One computer with several users signed in at the same time (a terminal server): the local interface for web pages is shared by
  all of them, so do not use it there.

## Security

- The local interface listens only on `127.0.0.1`. A site can print only after the user allows it, with the mouse, in a window of
  the agent. The answer is remembered and can be taken back in the menu, which also ends the connections of the site.
- **An allowed site and a paired server can print anything on any printer of the computer**, and they see its name and the names,
  drivers, addresses and status of its printers. Allow only what you trust. Commands of office printers (PJL, PostScript) are refused.
- Programs on the same computer can print without asking. They could print without PrintCourier as well.
- The agent talks to your server only over `https`. The key it gets when it is paired is encrypted for the current user on Windows,
  and readable only by the user on Linux.
- The log has names of printers and sites, never the content of labels.
- The agent sends nothing to anybody else. Once a day it asks GitHub for the latest version; set the environment variable
  `PRINTCOURIER_NO_UPDATES=1` to turn that off. On Windows it installs only an update signed by the same publisher.
- Found a vulnerability? Please report it privately, see [SECURITY.md](SECURITY.md).

## Contact

Questions, help with connecting your software, or other terms of use: [info@blahasoft.cz](mailto:info@blahasoft.cz). Problems and
ideas that others should see as well belong to [Issues](https://github.com/blahasoft/PrintCourier/issues).

## Build

[.NET 10 SDK](https://dotnet.microsoft.com/download), on Windows or Linux.

```
dotnet build PrintCourier.slnx
dotnet test tests/PrintCourier.Tests
```

| Folder | Content |
| --- | --- |
| `src/PrintCourier.Core` | protocol, connections, status of printers, CUPS, library for web pages |
| `src/PrintCourier.Windows` | agent for Windows (Windows Forms) |
| `src/PrintCourier.Desktop` | agent for Linux (Avalonia) and the command line |
| `samples/SampleServer` | sample server |
| `packaging`, `docs/releasing.md` | release files |

## License

© 2026 Jan Bláha (BlahaSoft). The source is public, but this is not an open source license:

- **You may** use PrintCourier for free, also in a company, connect your own software to it, install it at your customers, read and
  change the code.
- **You may not** use it to offer a competing product, such as another print agent or a printing service. If you need that, write to
  [info@blahasoft.cz](mailto:info@blahasoft.cz).
- The library for web pages and the sample server are under the MIT license, copy them wherever you need.

The exact terms are in [LICENSE.md](LICENSE.md) (PolyForm Shield 1.0.0 with an additional permission).
[Third-party software](THIRD-PARTY-NOTICES.md).
Zebra and ZPL are trademarks of Zebra Technologies; this project is not affiliated with them.
