"""
量「服务端反应延迟」：把网络往返、画面节拍、语音识别耗时分开看。

用一台假的手机连上被控端，做三件事：

1. 空闲时每 100ms 发一次心跳，量 PONG 往返。
   这个数字里只有「网络 + 被控端处理」，不含画面。它如果抖动很大，
   说明接收线程被什么东西挡住了（比如以前回 PONG 要抢视频帧的写锁）。

2. 以 60Hz 发鼠标移动，同时继续心跳，看画面对不对得上、心跳会不会被拖慢。
   这就是「手指在动、画面在追」时的真实状态。

3. 灌 3 秒 PCM 然后发 VOICE_STOP，量到 VOICE_FINAL / VOICE_ERROR 的耗时。
   这个数字就是用户说的「语音识别要等半天」。

用法：
    python latency_test.py              # 自动发现并连上
    python latency_test.py 192.168.1.5  # 指定地址
"""

import json
import socket
import struct
import sys
import threading
import time

DISCOVERY_PORT = 47820
DEFAULT_PORT = 47821

MSG_HELLO = 0x01
MSG_HELLO_ACK = 0x02
MSG_VIDEO = 0x10
MSG_MOUSE = 0x20
MSG_VOICE_START = 0x30
MSG_VOICE_STOP = 0x31
MSG_VOICE_FINAL = 0x33
MSG_VOICE_ERROR = 0x34
MSG_VOICE_AUDIO = 0x35
MSG_PING = 0x41
MSG_PONG = 0x42

HEADER = 7


def find_agent(timeout=4.0):
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    u.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        u.bind(("", DISCOVERY_PORT))
        u.settimeout(timeout)
        data, addr = u.recvfrom(8192)
        return json.loads(data.decode("utf-8")), addr[0]
    except (socket.timeout, OSError):
        return None, None
    finally:
        u.close()


def read_exactly(sock, n):
    buf = b""
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("closed")
        buf += chunk
    return buf


def write_frame(sock, type_, payload=b""):
    sock.sendall(b"MC" + bytes([type_]) + struct.pack(">I", len(payload)) + payload)


class Receiver(threading.Thread):
    def __init__(self, sock):
        super().__init__(daemon=True)
        self.sock = sock
        self.frames = 0
        self.frame_bytes = 0
        self.frame_times = []
        self.pongs = {}      # 时间戳 -> 发出时刻
        self.rtts = []
        self.voice_result = None   # (类型, 文本, 收到时刻)
        self.lock = threading.Lock()
        self.stop = False

    def run(self):
        try:
            while not self.stop:
                h = read_exactly(self.sock, HEADER)
                if h[0:2] != b"MC":
                    raise ConnectionError("bad magic")
                t = h[2]
                n = struct.unpack(">I", h[3:7])[0]
                payload = read_exactly(self.sock, n) if n else b""

                now = time.perf_counter()
                if t == MSG_VIDEO:
                    with self.lock:
                        self.frames += 1
                        self.frame_bytes = n
                        self.frame_times.append(now)
                elif t == MSG_PONG:
                    if len(payload) >= 8:
                        sent = struct.unpack(">Q", payload[:8])[0]
                        sent_at = self.pongs.pop(sent, None)
                        if sent_at is not None:
                            with self.lock:
                                self.rtts.append((now - sent_at) * 1000)
                elif t in (MSG_VOICE_FINAL, MSG_VOICE_ERROR):
                    with self.lock:
                        self.voice_result = (t, payload.decode("utf-8", "replace"), now)
        except Exception as e:
            print("  接收线程结束：", e)

    def snapshot_rtts(self):
        with self.lock:
            out = self.rtts[:]
            self.rtts.clear()
            return out


def stats(name, values, unit="ms"):
    if not values:
        print(f"  {name}: 没有样本")
        return
    v = sorted(values)
    avg = sum(v) / len(v)
    print(f"  {name}: 平均 {avg:6.1f}{unit}  p50 {v[len(v)//2]:6.1f}  "
          f"p90 {v[int(len(v)*0.9)]:6.1f}  最大 {v[-1]:6.1f}")


def main():
    host = sys.argv[1] if len(sys.argv) > 1 else None
    port = DEFAULT_PORT
    if host is None:
        info, host = find_agent()
        if host is None:
            print("没有发现被控端，先用 --host 指定地址")
            return
        port = info.get("port", DEFAULT_PORT)
        print(f"发现被控端 {info.get('name')} @ {host}:{port}")
    else:
        print(f"连接 {host}:{port}")

    sock = socket.create_connection((host, port), 4)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    write_frame(sock, MSG_HELLO, json.dumps({"device": "latency-test"}).encode())
    h = read_exactly(sock, HEADER)
    n = struct.unpack(">I", h[3:7])[0]
    ack = read_exactly(sock, n)
    print("  握手：", ack.decode("utf-8", "replace"))

    rx = Receiver(sock)
    rx.start()
    time.sleep(0.5)

    # ---- 1. 空闲时的心跳 ----
    print("\n[1] 空闲心跳 3 秒（每 100ms 一次）")
    deadline = time.perf_counter() + 3
    while time.perf_counter() < deadline:
        sent = int(time.perf_counter() * 1000)
        rx.pongs[sent] = time.perf_counter()
        write_frame(sock, MSG_PING, struct.pack(">Q", sent))
        time.sleep(0.1)
    time.sleep(0.3)
    idle_rtts = rx.snapshot_rtts()
    stats("往返", idle_rtts)

    with rx.lock:
        f0 = rx.frames
    time.sleep(1.0)
    with rx.lock:
        idle_fps = rx.frames - f0
    print(f"  空闲帧率：{idle_fps} fps")

    # ---- 2. 边动边心跳 ----
    print("\n[2] 60Hz 鼠标移动 3 秒（模拟手指在屏幕上划）")
    stop_evt = threading.Event()

    def mover():
        i = 0
        while not stop_evt.is_set():
            nx = (i * 700) % 65535
            ny = (i * 1200) % 65535
            write_frame(sock, MSG_MOUSE, struct.pack(">HHBB", nx, ny, 0, 0))
            i += 1
            time.sleep(1 / 60)

    mt = threading.Thread(target=mover, daemon=True)
    mt.start()

    deadline = time.perf_counter() + 3
    while time.perf_counter() < deadline:
        sent = int(time.perf_counter() * 1000)
        rx.pongs[sent] = time.perf_counter()
        write_frame(sock, MSG_PING, struct.pack(">Q", sent))
        time.sleep(0.1)

    stop_evt.set()
    mt.join(1)
    time.sleep(0.3)
    busy_rtts = rx.snapshot_rtts()
    stats("往返", busy_rtts)

    with rx.lock:
        times = rx.frame_times[:]
    gaps = [(times[i] - times[i - 1]) * 1000 for i in range(1, len(times))]
    stats("帧间隔", gaps)
    if gaps:
        print(f"  实际帧率：{1000 / (sum(gaps) / len(gaps)):.1f} fps，每帧 {rx.frame_bytes // 1024} KB")

    # ---- 3. 语音 ----
    print("\n[3] 语音：灌 3 秒 PCM，松手到出结果")
    write_frame(sock, MSG_VOICE_START, b"phone")
    time.sleep(0.2)
    # 16kHz 单声道 16bit，100ms 一包
    import math
    chunk = 1600
    for i in range(30):
        pcm = bytearray()
        for k in range(chunk):
            v = int(3000 * math.sin((i * chunk + k) * 0.05)
                    * (0.5 + 0.5 * math.sin((i * chunk + k) * 0.0007)))
            pcm += struct.pack("<h", v)
        write_frame(sock, MSG_VOICE_AUDIO, bytes(pcm))
        time.sleep(0.1)

    with rx.lock:
        rx.voice_result = None
    t_stop = time.perf_counter()
    write_frame(sock, MSG_VOICE_STOP)

    while time.perf_counter() - t_stop < 15:
        with rx.lock:
            res = rx.voice_result
        if res is not None:
            kind, text, at = res
            label = "FINAL" if kind == MSG_VOICE_FINAL else "ERROR"
            print(f"  松手 → {label}：{(at - t_stop) * 1000:.0f}ms   内容：{text[:40]!r}")
            break
        time.sleep(0.01)
    else:
        print("  15 秒内没有收到语音结果（模型没加载完？）")

    rx.stop = True
    sock.close()


if __name__ == "__main__":
    main()
