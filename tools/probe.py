"""Minict 被控端自测脚本。

不装手机就能验证整条链路，重点覆盖三个曾经出问题的地方：
1. 静默 10 秒连接是否还活着（ReceiveTimeout 的坑）
2. 鼠标消息是否真的把光标挪过去
3. 语音识别有没有起得来（本机不一定有麦克风，看的是事件回传）
"""

import ctypes
import json
import socket
import struct
import sys
import time

DISCOVERY_PORT = 47820
TCP_PORT = 47821

MSG = {
    0x01: "HELLO", 0x02: "HELLO_ACK", 0x10: "VIDEO", 0x20: "MOUSE",
    0x21: "WHEEL", 0x22: "KEY", 0x23: "TEXT",
    0x30: "VOICE_START", 0x31: "VOICE_STOP", 0x32: "VOICE_PARTIAL",
    0x33: "VOICE_FINAL", 0x34: "VOICE_ERROR",
    0x40: "STATS", 0x41: "PING", 0x42: "PONG",
}


def frame(mtype, payload=b""):
    return b"MC" + bytes([mtype]) + struct.pack(">I", len(payload)) + payload


def read_frame(sock):
    header = b""
    while len(header) < 7:
        chunk = sock.recv(7 - len(header))
        if not chunk:
            return None, None
        header += chunk
    if header[0:2] != b"MC":
        raise ValueError("bad magic: %r" % header[:2])
    mtype = header[2]
    length = struct.unpack(">I", header[3:7])[0]
    payload = b""
    while len(payload) < length:
        chunk = sock.recv(min(65536, length - len(payload)))
        if not chunk:
            return None, None
        payload += chunk
    return mtype, payload


def cursor_pos():
    pt = ctypes.wintypes.POINT() if hasattr(ctypes, "wintypes") else None
    class POINT(ctypes.Structure):
        _fields_ = [("x", ctypes.c_long), ("y", ctypes.c_long)]
    p = POINT()
    ctypes.windll.user32.GetCursorPos(ctypes.byref(p))
    return p.x, p.y


def test_discovery():
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    u.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        u.bind(("", DISCOVERY_PORT))
    except OSError as e:
        print("[DISCOVERY] bind failed:", e)
        return None
    u.settimeout(4)
    try:
        data, addr = u.recvfrom(8192)
        info = json.loads(data.decode("utf-8"))
        print("[DISCOVERY] ok from", addr, "->", json.dumps(info, ensure_ascii=False))
        return info
    except socket.timeout:
        print("[DISCOVERY] timeout")
        return None
    finally:
        u.close()


def main():
    print("=" * 58)
    if test_discovery() is None:
        print("发现失败，先确认被控端在跑")

    s = socket.create_connection(("127.0.0.1", TCP_PORT), timeout=5)
    s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)

    hello = json.dumps({"device": "probe-phone", "ver": 1}).encode()
    s.sendall(frame(0x01, hello))
    mtype, payload = read_frame(s)
    if mtype != 0x02:
        print("[HELLO] 失败, mtype=", mtype)
        return
    print("[HELLO] ok ->", payload.decode())

    # --- 采帧 + 帧大小（判断清晰度档位） ---
    frames = jpeg_ok = total = 0
    stats_seen = []
    t0 = time.time()
    while time.time() - t0 < 3.0:
        mtype, payload = read_frame(s)
        if mtype is None:
            print("[VIDEO] 连接提前断开！")
            return
        if mtype == 0x10:
            frames += 1
            total += len(payload)
            if payload[:2] == b"\xff\xd8":
                jpeg_ok += 1
        elif mtype == 0x40:
            stats_seen.append(payload.decode())
    dt = time.time() - t0
    print("[VIDEO] %d 帧 (合法 JPEG %d)  %.1f fps  平均 %.0f KB/帧"
          % (frames, jpeg_ok, frames / dt, total / max(1, frames) / 1024))
    for st in stats_seen[-2:]:
        print("        ", st)

    # --- 鼠标：把光标推到屏幕左上 1/4 处，再读回来核对 ---
    before = cursor_pos()
    target_x, target_y = 300, 200
    sw, sh = ctypes.windll.user32.GetSystemMetrics(0), ctypes.windll.user32.GetSystemMetrics(1)
    nx = int(target_x / sw * 65535)
    ny = int(target_y / sh * 65535)
    s.sendall(frame(0x20, struct.pack(">HHBB", nx, ny, 0, 0)))
    time.sleep(0.25)
    after = cursor_pos()
    moved = abs(after[0] - before[0]) > 5 or abs(after[1] - before[1]) > 5
    print("[MOUSE] 光标 %s -> %s  期望约 (%d,%d)  %s"
          % (before, after, target_x, target_y, "生效" if moved else "没动"))

    # --- 静默 10 秒，验证连接不会因为 ReceiveTimeout 被踢掉 ---
    print("[IDLE] 静默 10 秒…")
    s.settimeout(12)
    quiet_start = time.time()
    died = False
    while time.time() - quiet_start < 10.0:
        try:
            mtype, payload = read_frame(s)
        except socket.timeout:
            died = True
            break
        if mtype is None:
            died = True
            break
        if mtype == 0x10:
            continue
    print("[IDLE]", "连接被断开（异常）" if died else "10 秒后连接仍在（正常）")
    if died:
        s.close()
        return

    # 静默后再发鼠标，证明输入通道还活着
    s.sendall(frame(0x20, struct.pack(">HHBB", 32767, 32767, 0, 0)))
    time.sleep(0.2)
    mid = cursor_pos()
    print("[MOUSE] 静默后光标:", mid)

    # --- PING/PONG ---
    s.sendall(frame(0x41))
    s.settimeout(3)
    got_pong = False
    t0 = time.time()
    while time.time() - t0 < 3:
        mtype, payload = read_frame(s)
        if mtype == 0x42:
            got_pong = True
            break
    print("[PING]", "PONG ok" if got_pong else "没有 PONG")

    # --- 语音：起 1.5 秒再停，看回传 ---
    print("[VOICE] 发送 VOICE_START…")
    s.sendall(frame(0x30))
    events = []
    t0 = time.time()
    s.settimeout(4)
    while time.time() - t0 < 1.5:
        try:
            mtype, payload = read_frame(s)
        except socket.timeout:
            break
        if mtype in (0x32, 0x33, 0x34):
            events.append((MSG.get(mtype), payload.decode("utf-8", "replace")))
        elif mtype == 0x10:
            continue
    s.sendall(frame(0x31))
    t0 = time.time()
    while time.time() - t0 < 4:
        try:
            mtype, payload = read_frame(s)
        except socket.timeout:
            break
        if mtype in (0x32, 0x33, 0x34):
            events.append((MSG.get(mtype), payload.decode("utf-8", "replace")))
            if mtype in (0x33, 0x34):
                break
        elif mtype == 0x10:
            continue

    if events:
        for name, text in events[:8]:
            print("        %s: %s" % (name, text))
    else:
        print("        没有收到语音事件（可能没有麦克风，或被控端未响应）")

    s.close()
    print("=" * 58)


if __name__ == "__main__":
    main()
