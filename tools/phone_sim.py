#!/usr/bin/env python3
"""
模拟主控端（手机）的真实行为，验证被控端在"高频触摸 + 心跳"下仍持续推流。

与 probe.py 的区别：probe 只做单次点击验证；这个脚本按手机端的真实节奏跑，
包括手指滑动时每秒上百条移动事件（手机端会合并，但极端情况仍可能突发），
用来确认被控端的接收线程不会被输入事件拖住、视频帧不会断。

用法: python phone_sim.py [秒数]
"""
import json
import socket
import struct
import sys
import threading
import time

DISCOVERY_PORT = 47820
MAGIC = b"MC"

T_HELLO, T_ACK, T_VIDEO = 0x01, 0x02, 0x10
T_MOUSE, T_PING, T_PONG = 0x20, 0x41, 0x42


def find_agent(timeout=4.0):
    """被动收广播。被控端每 1.5 秒发一次，不需要主动查询。"""
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    s.bind(("", DISCOVERY_PORT))
    s.settimeout(timeout)
    try:
        data, addr = s.recvfrom(8192)
        return json.loads(data.decode("utf-8")), addr[0]
    except socket.timeout:
        return None, None
    finally:
        s.close()


def frame(ftype, payload=b""):
    return MAGIC + bytes([ftype]) + struct.pack(">I", len(payload)) + payload


def read_frame(sock):
    header = b""
    while len(header) < 7:
        chunk = sock.recv(7 - len(header))
        if not chunk:
            return None
        header += chunk
    if header[:2] != MAGIC:
        raise ValueError("bad magic")
    ftype = header[2]
    length = struct.unpack(">I", header[3:])[0]
    payload = b""
    while len(payload) < length:
        chunk = sock.recv(length - len(payload))
        if not chunk:
            return None
        payload += chunk
    return ftype, payload


def main():
    seconds = int(sys.argv[1]) if len(sys.argv) > 1 else 8

    info, host = find_agent()
    if not info:
        print("FAIL 没发现被控端")
        return 1

    print(f"[发现] {info['name']} @ {host}:{info['port']}  {info['w']}x{info['h']}")

    sock = socket.create_connection((host, info["port"]), timeout=4)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    sock.sendall(frame(T_HELLO, b'{"device":"android","ver":1,"watch":0}'))

    ftype, payload = read_frame(sock)
    if ftype != T_ACK:
        print(f"FAIL 握手失败: {ftype}")
        return 1
    print(f"[握手] {payload.decode()}")

    frames = {"count": 0, "bytes": 0, "last": 0.0}
    stopped = threading.Event()

    def reader():
        while not stopped.is_set():
            try:
                f = read_frame(sock)
            except Exception as e:
                print(f"[读] 结束: {e}")
                return
            if f is None:
                print("[读] 对端关闭")
                return
            t, p = f
            if t == T_VIDEO:
                frames["count"] += 1
                frames["bytes"] += len(p)
                frames["last"] = time.time()
            elif t == T_PONG:
                pass
            elif t in (0x40,):
                pass

    threading.Thread(target=reader, daemon=True).start()

    # 先等首帧
    t0 = time.time()
    while frames["count"] == 0 and time.time() - t0 < 6:
        time.sleep(0.05)
    if frames["count"] == 0:
        print("FAIL 6 秒内没有收到任何视频帧")
        return 1
    print(f"[首帧] {(time.time() - t0) * 1000:.0f} ms")

    # 模拟手指滑动：20 秒内每 8ms 一条移动事件，同时每 3 秒一次心跳
    sent = 0
    start = time.time()
    next_ping = start + 3
    while time.time() - start < seconds:
        nx = int((time.time() - start) % 1.0 * 65535)
        sock.sendall(frame(T_MOUSE, struct.pack(">HHBB", nx, 32767, 0, 0)))
        sent += 1

        if time.time() >= next_ping:
            sock.sendall(frame(T_PING))
            next_ping += 3

        time.sleep(0.008)

    time.sleep(1.0)
    stopped.set()

    span = max(0.1, time.time() - start)
    fps = frames["count"] / span
    print(f"[输入] 发送移动事件 {sent} 条（{sent / span:.0f}/s）")
    print(f"[视频] {frames['count']} 帧 / {span:.1f}s = {fps:.1f} fps，"
          f"平均 {frames['bytes'] // max(1, frames['count']) // 1024} KB/帧")
    print(f"[存活] {'正常' if frames['last'] > time.time() - 2 else '超过 2 秒没有新帧'}")

    ok = frames["last"] > time.time() - 2 and fps > 5
    sock.close()
    print("=" * 60)
    print("PASS 高频输入下画面持续推送" if ok else "FAIL 输入把推流拖住了")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
