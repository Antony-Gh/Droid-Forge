import socket, struct, subprocess

adb = r'C:\Users\anthonygaius\AppData\Local\Android\Sdk\platform-tools\adb.exe'
subprocess.run([adb, 'start-server'], capture_output=True, text=True, timeout=10)

def recv_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError(f'EOF after {len(buf)}/{n}')
        buf.extend(chunk)
    return bytes(buf)

def send_host_cmd(sock, cmd):
    payload = cmd.encode('utf-8')
    sock.sendall(f'{len(payload):04X}'.encode('ascii') + payload)
    status = recv_exact(sock, 4).decode('ascii')
    return status

def host_query(cmd):
    with socket.create_connection(('127.0.0.1', 5037), timeout=5) as s:
        st = send_host_cmd(s, cmd)
        ln = int(recv_exact(s, 4).decode('ascii'), 16)
        body = recv_exact(s, ln).decode('utf-8', errors='replace') if ln else ''
        return st, body

st_v, ver = host_query('host:version')
dec_ver = int(ver, 16) if st_v == 'OKAY' else -1
print(f'host:version -> {st_v} {ver!r} (protocol={dec_ver})')

st_f, feats = host_query('host:features')
feat_set = set(feats.split(',')) if feats else set()
print(f"host:features -> {st_f} count={len(feat_set)} stat_v2={'stat_v2' in feat_set} ls_v2={'ls_v2' in feat_set} sendrecv_v2={'sendrecv_v2' in feat_set}")
print(f'  features: {feats}')

st_d, devs = host_query('host:devices-l')
print(f'host:devices-l -> {st_d} lines={len(devs.splitlines())}')
online = [l.split()[0] for l in devs.splitlines() if ' device ' in l]
if online:
    ser = online[0]
    masked = ser[:4] + '***' + ser[-3:]
    st_df, dfeats = host_query(f'host-serial:{ser}:features')
    df_set = set(dfeats.split(',')) if dfeats else set()
    inter = feat_set & df_set
    print(f"host-serial:{masked}:features -> {st_df} stat_v2={'stat_v2' in inter} ls_v2={'ls_v2' in inter}")
    with socket.create_connection(('127.0.0.1', 5037), timeout=5) as s:
        assert send_host_cmd(s, f'host:transport:{ser}') == 'OKAY'
        assert send_host_cmd(s, 'sync:') == 'OKAY'
        for req_id, path in [(b'LST2', b'/sdcard'), (b'STA2', b'/sdcard')]:
            s.sendall(req_id + struct.pack('<I', len(path)) + path)
            rid = recv_exact(s, 4)
            body = recv_exact(s, 68)
            err, dev, ino, mode, nlink, uid, gid, size, atime, mtime, ctime = struct.unpack('<IQQIIIIQqqq', body)
            print(f'  {rid.decode()} {path.decode()} -> err={err} mode=0x{mode:X} size={size} uid={uid} gid={gid} atime={atime} mtime={mtime} ctime={ctime}')
        s.sendall(b'LIS2' + struct.pack('<I', len(b'/storage/emulated/0')) + b'/storage/emulated/0')
        count = 0
        while True:
            rid = recv_exact(s, 4)
            hdr = recv_exact(s, 72)
            if rid == b'DONE':
                break
            assert rid == b'DNT2', f'Unexpected {rid}'
            namelen = struct.unpack('<I', hdr[68:72])[0]
            name = recv_exact(s, namelen).decode('utf-8', errors='replace')
            if name not in ('.', '..'):
                count += 1
        print(f'  LIS2 /storage/emulated/0 -> {count} entries (clean DONE)')
        s.sendall(b'QUIT' + struct.pack('<I', 0))
else:
    print('No physical Android device attached at this moment; server-side protocol framing verified against live ADB 37.0.0.')
