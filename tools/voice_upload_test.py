"""
模拟手机端"按住说话"，验证新的音频上传链路。

和真实手机走的是同一条路径：
    VOICE_START("phone") → 每 100ms 一个 VOICE_AUDIO(3200 字节 PCM) → VOICE_STOP

区别只在于音频来源：手机是麦克风，这里是 models 里的测试语音文件。

用法：
    python voice_upload_test.py                 # 默认用 models/test/test-0.wav
    python voice_upload_test.py 1.0             # 1 倍速（真实节奏）
    python voice_upload_test.py 4.0             # 4 倍速灌入，测解码会不会追不上
"""

import json
import queue
import socket
import struct
import sys
import time
import threading
import wave
from pathlib import Path

DISCOVERY_PORT = 47820
DEFAULT_PORT = 47821

MSG_HELLO = 0x01
MSG_HELLO_ACK = 0x02
MSG_STATS = 0x40
MSG_PONG = 0x42
MSG_VOICE_START = 0x30
MSG_VOICE_STOP = 0x31
MSG_VOICE_PARTIAL = 0x32
MSG_VOICE_FINAL = 0x33
MSG_VOICE_ERROR = 0x34
MSG_VOICE_AUDIO = 0x35

CHUNK_MS = 100
SAMPLE_RATE = 16000

ROOT = Path(__file__).resolve().parent.parent
WAV = ROOT / "models" / "test" / "test-0.wav"


def find_agent(timeout=4.0):
    """
    和 probe.py 一样：直接监听发现端口等被控端自己广播。
    比"主动发查询"可靠——被控端是周期广播，不是请求-应答模式。
    """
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


def send_frame(sock, mtype, payload=b""):
    sock.sendall(b"MC" + bytes([mtype]) + struct.pack(">i", len(payload)) + payload)


def recv_frame(sock):
    header = b""
    while len(header) < 7:
        part = sock.recv(7 - len(header))
        if not part:
            return None, b""
        header += part
    if header[:2] != b"MC":
        raise IOError("bad magic")
    mtype = header[2]
    length = struct.unpack(">i", header[3:])[0]
    payload = b""
    while len(payload) < length:
        part = sock.recv(length - len(payload))
        if not part:
            return None, b""
        payload += part
    return mtype, payload


def main():
    speed = float(sys.argv[1]) if len(sys.argv) > 1 else 1.0

    if not WAV.exists():
        print(f"缺少测试音频: {WAV}")
        return 1

    with wave.open(str(WAV), "rb") as w:
        ch, width, rate, frames = w.getnchannels(), w.getsampwidth(), w.getframerate(), w.getnframes()
        pcm = w.readframes(frames)

    print(f"[音频] {WAV.name}  {ch}ch {width*8}bit {rate}Hz  {frames/rate:.2f}s  速度 x{speed}")
    if ch != 1 or width != 2 or rate != 16000:
        print("!! 测试音频必须是 16k / 单声道 / 16bit，否则识别必然失败")
        return 1

    info, host = find_agent()
    if not info:
        print("!! 没有发现被控端，确认电脑端在跑、防火墙放行专用网络")
        return 1

    print(f"[发现] {info.get('name')} @ {host}:{info.get('port', DEFAULT_PORT)}")

    sock = socket.create_connection((host, info.get("port", DEFAULT_PORT)), timeout=5)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)

    send_frame(sock, MSG_HELLO, json.dumps({"device": "probe-phone", "ver": 1}).encode())
    mtype, payload = recv_frame(sock)
    if mtype != MSG_HELLO_ACK:
        print(f"!! 握手失败 type={mtype}")
        return 1
    print("[握手]", payload.decode())

    sock.settimeout(None)

    # 收帧必须放在独立线程：主线程按 100ms 节奏推音频，中间要能读回结果。
    # 不能用"带超时的 recv"来代替——超时会读到半个帧头，字节流就错位了。
    inbox = queue.Queue()

    def reader():
        try:
            while True:
                mtype, payload = recv_frame(sock)
                if mtype is None:
                    break
                inbox.put((mtype, payload))
        except Exception:
            pass
        finally:
            inbox.put((None, b""))

    threading.Thread(target=reader, daemon=True).start()

    # 和手机一致：先开麦（这里没有麦，直接发 START），再推音频
    send_frame(sock, MSG_VOICE_START, b"phone")
    print("[语音] VOICE_START('phone')")

    chunk_bytes = SAMPLE_RATE * 2 * CHUNK_MS // 1000  # 3200
    sent = 0
    started = time.time()
    partials = []
    final = None
    error = None

    def drain():
        nonlocal final, error
        while True:
            try:
                mtype, payload = inbox.get_nowait()
            except queue.Empty:
                return
            if mtype == MSG_VOICE_PARTIAL:
                text = payload.decode("utf-8", "ignore")
                if not partials or partials[-1] != text:
                    partials.append(text)
                    print(f"  · {time.time()-started:5.1f}s  {text}")
            elif mtype == MSG_VOICE_FINAL:
                final = payload.decode("utf-8", "ignore")
            elif mtype == MSG_VOICE_ERROR:
                error = payload.decode("utf-8", "ignore")

    for offset in range(0, len(pcm), chunk_bytes):
        block = pcm[offset:offset + chunk_bytes]
        if len(block) % 2:
            block = block[:-1]

        tick = time.time()
        send_frame(sock, MSG_VOICE_AUDIO, block)
        sent += 1

        # 推一块等一块，和手机录音的节奏完全一致
        wait = (CHUNK_MS / 1000.0) / speed - (time.time() - tick)
        if wait > 0:
            time.sleep(wait)
        drain()

    send_frame(sock, MSG_VOICE_STOP)
    print(f"[语音] 推完 {sent} 块（{sent*CHUNK_MS/1000:.1f}s 音频），VOICE_STOP")

    # 等收尾解码结果
    end = time.time() + 6
    while time.time() < end and final is None and error is None:
        time.sleep(0.05)
        drain()

    sock.close()

    print()
    if error:
        print("FAIL 电脑端报错:", error)
        return 1
    if not final:
        print("FAIL 没有收到最终结果")
        return 1

    print("最终结果:", final)
    # SenseVoice 是非流式模型，松手才出整段文字，所以中间结果必然是 0 次。
    # 这里打印出来是为了别让人误以为中间链路坏了。
    print("中间结果:", len(partials), "次更新（非流式模型不出中间结果，属正常）")
    print("PASS 手机音频 → 电脑识别链路通")
    return 0


if __name__ == "__main__":
    sys.exit(main())
