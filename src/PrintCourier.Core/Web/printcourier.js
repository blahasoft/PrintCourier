// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jan Bláha (BlahaSoft)
//
// PrintCourier: silent printing from a web page through the agent on this computer (ws://127.0.0.1).
//
//   import { connect } from './printcourier.js';
//   const agent = await connect();                  // the first time the agent asks the user to allow this site
//   agent.printers;                                 // [{ name, driver, port, default, status: { code, text } }]
//   await agent.print({ printer: 'Zebra', format: 'zpl', data: '^XA^FO50,50^A0N,40,40^FDHello^FS^XZ' });
//   agent.addEventListener('printers', e => …);     // printers or their status changed (e.detail)
//   agent.addEventListener('close', e => …);        // the agent stopped or the connection broke
//
// print() resolves when the printer has taken the job over. It rejects with PrintError; notReady = true means that the
// printer was not ready (offline, out of labels…) and nothing was printed, so it is safe to print again.
// Formats: 'zpl' (sent unchanged) and 'pdf' (rendered by the printer driver).
// Data: a string (ZPL), Uint8Array, ArrayBuffer or Blob (a PDF file).

/** Ports the agent listens on, in this order. */
export const PORTS = [8743, 8744, 8745];

const PROTOCOL = 'printcourier.v1';

export class PrintError extends Error {
  constructor(message, notReady = false) {
    super(message);
    this.name = 'PrintError';
    /** The printer was not ready and nothing was printed. */
    this.notReady = notReady;
  }
}

/** Connection to the agent; create it with connect(). */
export class Agent extends EventTarget {
  #socket;
  #pending = new Map();
  #lastId = 0;

  constructor(socket, hello) {
    super();
    this.#socket = socket;
    this.version = hello.version;
    /** windows, linux or macos */
    this.os = hello.os;
    this.computer = hello.computer;
    this.printers = hello.printers ?? [];
    socket.addEventListener('message', e => this.#receive(e.data));
    socket.addEventListener('close', () => {
      for (const { reject } of this.#pending.values()) {
        reject(new PrintError('The connection to PrintCourier broke; the job may not have been printed.'));
      }
      this.#pending.clear();
      this.dispatchEvent(new Event('close'));
    });
  }

  get connected() {
    return this.#socket.readyState === WebSocket.OPEN;
  }

  /**
   * Prints a file and waits until the printer takes it over.
   * @param {{ printer: string, format?: 'zpl'|'pdf', data: string|Uint8Array|ArrayBuffer|Blob, title?: string }} job
   */
  async print({ printer, format = 'zpl', data, title }) {
    const content = await toBase64(data);
    if (!this.connected) {
      throw new PrintError('PrintCourier is not connected.', true);
    }

    const id = String(++this.#lastId);
    return new Promise((resolve, reject) => {
      this.#pending.set(id, { resolve, reject });
      this.#socket.send(JSON.stringify({ type: 'print', id, printer, format, title, data: content }));
    });
  }

  close() {
    this.#socket.close();
  }

  #receive(text) {
    const message = parse(text);
    if (message?.type === 'printers') {
      this.printers = message.printers ?? [];
      this.dispatchEvent(new CustomEvent('printers', { detail: this.printers }));
    } else if (message?.type === 'printed' && this.#pending.has(message.id)) {
      const { resolve, reject } = this.#pending.get(message.id);
      this.#pending.delete(message.id);
      if (message.ok) {
        resolve();
      } else {
        reject(new PrintError(message.error ?? 'Printing failed.', !!message.notReady));
      }
    }
  }
}

/**
 * Connects to the agent on this computer. The first time the agent asks the user whether this site may print, so the limit is
 * long. For a site on the internet, Chrome also asks once for access to the local network.
 * @param {{ ports?: number[], timeout?: number }} [options] timeout in ms for one port (60 s by default)
 * @returns {Promise<Agent>}
 */
export async function connect({ ports = PORTS, timeout = 60000 } = {}) {
  let cause;
  for (const port of ports) {
    try {
      return await connectTo(port, timeout);
    } catch (error) {
      cause = error;
    }
  }

  throw new Error('PrintCourier is not running on this computer, or this site is not allowed to print.', { cause });
}

function connectTo(port, timeout) {
  return new Promise((resolve, reject) => {
    const socket = new WebSocket(`ws://127.0.0.1:${port}/`, PROTOCOL);
    const timer = setTimeout(() => {
      socket.close();
      reject(new Error(`Port ${port}: no answer.`));
    }, timeout);
    const fail = () => {
      clearTimeout(timer);
      reject(new Error(`Port ${port}: connection failed.`));
    };
    const first = e => {
      const message = parse(e.data);
      if (message?.type === 'hello') {
        socket.removeEventListener('message', first);
        clearTimeout(timer);
        resolve(new Agent(socket, message));
      }
    };
    socket.addEventListener('message', first);
    socket.addEventListener('error', fail);
    socket.addEventListener('close', fail);
  });
}

function parse(text) {
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
}

async function toBase64(data) {
  let bytes;
  if (typeof data === 'string') {
    bytes = new TextEncoder().encode(data);
  } else if (data instanceof Blob) {
    bytes = new Uint8Array(await data.arrayBuffer());
  } else if (data instanceof ArrayBuffer) {
    bytes = new Uint8Array(data);
  } else if (ArrayBuffer.isView(data)) {
    bytes = new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
  } else {
    throw new TypeError('data must be a string, Uint8Array, ArrayBuffer or Blob');
  }

  let binary = '';
  for (let i = 0; i < bytes.length; i += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }

  return btoa(binary);
}
