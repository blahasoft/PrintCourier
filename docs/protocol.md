# PrintCourier protocol, version 1

The agent always is the side that prints. It exchanges JSON messages over a WebSocket, in two situations:

- **A web page** on the same computer connects to the agent at `ws://127.0.0.1:8743/`. The library
  [`printcourier.js`](../src/PrintCourier.Core/Web/printcourier.js) does everything below for you.
- **A server**: the agent connects out to it, so nothing has to be opened in a firewall. The computer is paired with the server
  once, with a code.

`samples/SampleServer` is a complete server in one file.

## Pairing with a server

The server shows a one-time code to a signed-in user, the user types the address of the server and the code in PrintCourier.
The address may contain a path; the agent adds `/api/printcourier/v1/…` to it. It must be `https`, except for `localhost`.

```http
POST /api/printcourier/v1/pair
Content-Type: application/json

{ "code": "K7QM4XPA", "computer": "WAREHOUSE-1", "os": "windows", "protocol": 1 }
```

`os` is `windows`, `linux` or `macos`. The answer has the key of this computer and the name shown to the user:

```json
{ "key": "…", "name": "Example Shop" }
```

An error is any other status with `application/problem+json`; `detail` (or `title`) is shown to the user. Status 429 means too
many attempts.

What the server should do: let a code work once and only for a few minutes, limit the number of attempts, make the key long and
random (256 bits), and store only its hash.

## Connection to a server

```http
GET /api/printcourier/v1/socket
Authorization: Bearer <key>
Sec-WebSocket-Protocol: printcourier.v1
```

- Status 401 means that the server does not know the key. The agent deletes it and waits for a new pairing, so do not return it
  for a temporary problem.
- After any other failure the agent tries again after 2, 4, 8 … at most 60 seconds.
- The agent sends `hello`, the server answers `welcome`. Then the server sends `print` whenever it wants.
- The server has to send something at least once in 100 seconds (`ping` is enough), or the agent drops the connection and makes
  a new one.

## Connection from a web page

`ws://127.0.0.1:8743/` with the subprotocol `printcourier.v1`; when the port is taken, the agent uses 8744 or 8745. The first
time a site (its `Origin`) connects, the agent asks the user, and the connection waits for the answer. A denied site gets 403.
After connecting, the agent sends `hello` and the page may send `print`; `welcome`, `ping` and `goodbye` are not used. When the user
takes the permission back, the agent ends the connection.

The agent asks about one site at a time. A site that got no answer is asked about again after a minute at the earliest, and after
five refused questions in ten minutes the agent asks nothing for a while; until then such sites get 403.

A page on the internet has to be on `https`. Chrome asks the user once whether the site may access devices on the local network.

A program on the same computer can connect as well. It sends no `Origin`, so the agent does not ask.

Have your own copy of `printcourier.js` on your site. The agent does not give it to other sites on purpose: code loaded from a
local port could come from any program that got the port first.

## Messages

Every message is a JSON object with a `type`. Ignore messages and fields you do not know. A message can have at most 24 MB.

### `hello` (agent)

```json
{
  "type": "hello", "protocol": 1, "version": "2.0.0", "os": "windows", "computer": "WAREHOUSE-1",
  "printers": [
    { "name": "Zebra", "driver": "ZDesigner GK420d", "port": "USB001", "default": true, "status": { "code": "ready" } },
    { "name": "Labels 2", "driver": "ZDesigner ZD421", "port": "10.0.0.21", "default": false,
      "status": { "code": "paper", "text": "The printer is out of labels." } }
  ]
}
```

At most 50 printers. `status.text` is a description for people, in the language of the agent.

| `status.code` | Meaning | Does the agent print? |
| --- | --- | --- |
| `ready` | Nothing is wrong, as far as the agent knows. | yes |
| `offline` | The printer is offline in the system. | no |
| `paused` | The queue or the printer is paused. | no |
| `paper` | Out of labels (reported by the printer itself). | no |
| `head` | The print head is open (reported by the printer itself). | no |
| `ribbon` | Out of ribbon (reported by the printer itself). | no |
| `warning` | The system or the network reports a problem that is not certain. Treat an unknown code the same way. | it tries |

### `printers` (agent)

The list of printers or their status changed. `printers` is the same as in `hello`. The agent checks every 30 seconds and after
every job.

### `print` (server or page)

```json
{ "type": "print", "id": "42", "printer": "Zebra", "format": "zpl", "data": "XlhBXkZPNDAsNDBeRkRIaV5GU15YWg==", "title": "Order 1001" }
```

- `id`: string or number of your choice, unique in the connection.
- `format`: `zpl` goes to the printer unchanged (data with PJL or PostScript commands is refused), `pdf` is rendered by the printer driver on the paper set for the printer. Every
  page fills the paper and keeps its proportions.
- `data`: the file in base64.
- `title`: name of the job in the print queue (optional, at most 80 characters are used).

Jobs are printed one at a time, in the order they came. At most 1000 jobs and 96 MB of data (in base64) can wait in one connection;
the agent refuses the others with `notReady`.

### `printed` (agent)

```json
{ "type": "printed", "id": "42", "ok": true }
{ "type": "printed", "id": "43", "ok": false, "notReady": true, "error": "Printer \"Zebra\" is not ready: The printer is out of labels. Nothing was printed." }
```

- `ok`: the printer has taken the job over. It does not only mean that the job is in the queue. The agent cannot see paper that
  jams afterwards.
- `notReady`: the printer was not ready and nothing was printed, not even later: the job was not sent, or it was removed from
  the queue. It is safe to print again. Without `notReady`, somebody should look first whether the label came out.
- `id` always comes back as a string.

When the connection breaks before `printed` arrives, the result of the job is not known.

### `welcome`, `ping`, `goodbye` (server)

```json
{ "type": "welcome" }
{ "type": "ping" }
{ "type": "goodbye", "reason": "The computer was removed by an administrator." }
```

After `goodbye` the agent deletes the key, shows the reason and waits for a new pairing.

## Compatibility

New fields and messages can be added to version 1. A change that would break existing servers or pages gets a new number, a new
subprotocol and a new address.
