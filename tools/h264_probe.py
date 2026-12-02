"""H.264 链路探针：握手 → 收若干帧 → 落成裸流 → 用 PyAV 解码验证。

用法：python tools/h264_probe.py [host] [帧数]
"""

import json
import socket
import struct
import sys
from pathlib import Path

HOST = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
WANT = int(sys.argv[2]) if len(sys.argv) > 2 else 60
PORT = 47821

MSG_HELLO = 0x01
MSG_HELLO_ACK = 0x02
MSG_VIDEO = 0x10
MSG_STATS = 0x40
MSG_REQUEST_IDR = 0x43


def read_exactly(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("连接被关闭")
        buf += chunk
    return bytes(buf)


def write_frame(sock, type_, payload=b""):
    sock.sendall(b"MC" + bytes([type_]) + struct.pack(">I", len(payload)) + payload)


def read_frame(sock):
    head = read_exactly(sock, 7)
    if head[:2] != b"MC":
        raise ValueError(f"帧头不对：{head[:4]!r}")
    return head[2], read_exactly(sock, struct.unpack(">I", head[3:7])[0])


def main():
    sock = socket.create_connection((HOST, PORT), 5)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    write_frame(sock, MSG_HELLO, json.dumps({"device": "h264-probe"}).encode())

    t, p = read_frame(sock)
    if t != MSG_HELLO_ACK:
        print(f"握手指望 0x02，收到 0x{t:02X}")
        return 1
    info = json.loads(p)
    print(f"握手：{info}")
    if info.get("enc") != "h264":
        print("!! 服务端没用 H.264，后面就不用验了")
        return 1

    out = Path("out_probe.h264")
    frames = 0
    total = 0
    keyframes = 0

    with out.open("wb") as f:
        while frames < WANT:
            t, payload = read_frame(sock)
            if t == MSG_STATS:
                continue
            if t != MSG_VIDEO:
                continue
            f.write(payload)
            total += len(payload)
            frames += 1
            if b"\x00\x00\x01" in payload:
                # 找 IDR（NAL type 5）
                for i in range(len(payload) - 4):
                    if payload[i] == 0 and payload[i + 1] == 0 and payload[i + 2] == 1:
                        if payload[i + 3] & 0x1F == 5:
                            keyframes += 1
                            break

    print(f"收到 {frames} 帧，{total/1024:.0f} KB，平均 {total*8/1000/(frames/30):.0f} kbps，关键帧 {keyframes} 个")

    try:
        import av
    except ImportError:
        print("（没装 PyAV，跳过解码验证）")
        return 0

    ctx = av.CodecContext.create("h264", "r")
    decoded = 0
    last = None
    for pkt in ctx.parse(out.read_bytes()):
        for fr in ctx.decode(pkt):
            decoded += 1
            last = fr

    print(f"解码 {decoded} 帧", end="")
    if last is not None:
        print(f"，{last.width}x{last.height} {last.format.name}")
        last.to_image().save("out_probe.png")
    else:
        print(" —— 一帧都解不出来")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
