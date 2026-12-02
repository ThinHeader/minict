"""音频链路探针：连接被控端，统计 AUDIO 包的到达情况。

用法：python tools/audio_probe.py [host] [秒数]

验证点：
1. 握手里有没有 audio 字段（采样率/声道数）
2. 电脑出声期间 AUDIO 包是否持续到达、包大小是否约 7680 字节
3. 电脑安静时是否真的零流量
"""
import json
import socket
import struct
import sys
import time

host = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
seconds = float(sys.argv[2]) if len(sys.argv) > 2 else 15.0

MAGIC = b"MC"


def read_exact(s, n):
    buf = b""
    while len(buf) < n:
        chunk = s.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("对端关闭")
        buf += chunk
    return buf


def read_frame(s):
    head = read_exact(s, 7)
    if head[:2] != MAGIC:
        raise ValueError("魔数不对")
    t = head[2]
    ln = struct.unpack(">I", head[3:7])[0]
    payload = b""
    while len(payload) < ln:
        chunk = s.recv(min(1 << 20, ln - len(payload)))
        if not chunk:
            raise ConnectionError("对端关闭")
        payload += chunk
    return t, payload


s = socket.create_connection((host, 47821), timeout=10)
hello = b'{"device":"audio-probe"}'
s.sendall(MAGIC + bytes([0x01]) + struct.pack(">I", len(hello)) + hello)

ack_type, ack_payload = read_frame(s)
assert ack_type == 0x02, f"期望 HELLO_ACK，收到 0x{ack_type:02x}"
info = json.loads(ack_payload.decode())
print(f"握手: name={info['name']} enc={info['enc']} w={info['w']}x{info['h']}")
print(f"音频参数: {info.get('audio', '（无——电脑端推不了音频）')}")

s.settimeout(3.0)

audio_pkts = 0
audio_bytes = 0
video_pkts = 0
other = {}
start = time.time()
deadline = start + seconds

while time.time() < deadline:
    try:
        t, payload = read_frame(s)
    except (socket.timeout, TimeoutError):
        continue
    if t == 0x11:
        audio_pkts += 1
        audio_bytes += len(payload)
    elif t == 0x10:
        video_pkts += 1
    else:
        other[t] = other.get(t, 0) + 1

elapsed = time.time() - start
print(f"\n收了 {elapsed:.1f}s：")
print(f"  AUDIO 0x11: {audio_pkts} 包 / {audio_bytes/1024:.0f} KB"
      f"（{audio_bytes*8/1000/max(elapsed,0.001):.0f} kbps）"
      + (f"  平均包 {audio_bytes//audio_pkts}B" if audio_pkts else ""))
print(f"  VIDEO 0x10: {video_pkts} 包")
print(f"  其他: { {hex(k): v for k, v in other.items()} }")

if audio_pkts == 0:
    print("\n!! 一个音频包都没收到 —— 确认测试期间电脑有出声？")
    sys.exit(1)
print("\nOK：音频链路通了")
