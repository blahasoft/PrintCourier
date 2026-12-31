# Pretend Zebra: port, output file, mode file ("ok", "paper", "silent")
import socket, sys, threading
port, out, mode = int(sys.argv[1]), sys.argv[2], sys.argv[3]
s = socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); s.bind(('127.0.0.1', port)); s.listen()
def serve(c):
    data = b''
    while True:
        part = c.recv(4096)
        if not part: break
        data += part
        if data == b'~HS':
            m = open(mode).read().strip()
            if m != 'silent':
                p = 1 if m == 'paper' else 0
                c.sendall(f'\x02030,{p},0,0000,000,0,0,0,000,0,0,0\x03\r\n\x02000,0,0,0,0,2,4,0,00000000,1,000\x03\r\n\x021234,0\x03\r\n'.encode())
    if data and data != b'~HS': open(out, 'ab').write(data + b'\n--\n')
    c.close()
while True: threading.Thread(target=serve, args=(s.accept()[0],), daemon=True).start()
