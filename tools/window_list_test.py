"""
验证"窗口直选"链路：LIST_WINDOWS → WINDOW_LIST → ACTIVATE_WINDOW。

手机端点「窗口」按钮走的就是这条路。电脑不在手上也能确认：
枚举出来的窗口对不对、hwnd 能不能真的切过去。

用法：
    python window_list_test.py               # 只列窗口
    python window_list_test.py 0             # 列完再切到第 0 个
    python window_list_test.py 2             # 切到第 2 个（系统会弹个记事本占位验证）
"""

import json
import queue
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
MSG_LIST_WINDOWS = 0x24
MSG_WINDOW_LIST = 0x25
MSG_ACTIVATE_WINDOW = 0x26

FLAG_MIN = 0x01
FLAG_FG = 0x02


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


def decode_windows(payload):
    """和后端 WindowList.Encode 严格对应。"""
    if len(payload) < 2:
        return []
    off = 0

    def u8():
        nonlocal off
        v = payload[off]
        off += 1
        return v

    def u16():
        return (u8() << 8) | u8()

    def u32():
        v = 0
        for _ in range(4):
            v = (v << 8) | u8()
        return v

    def s(n):
        nonlocal off
        v = payload[off:off + n].decode("utf-8", "replace")
        off += n
        return v

    count = u16()
    out = []
    for _ in range(count):
        hwnd = u32()
        flags = u8()
        proc = s(u16())
        title = s(u16())
        out.append({
            "hwnd": hwnd,
            "title": title,
            "proc": proc,
            "min": bool(flags & FLAG_MIN),
            "fg": bool(flags & FLAG_FG),
        })
    return out


def main():
    target = int(sys.argv[1]) if len(sys.argv) > 1 else None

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

    # 视频帧会一直涌进来，收包必须独立线程并过滤，否则永远读不到清单
    inbox = queue.Queue()
    stop = threading.Event()

    def reader():
        try:
            while not stop.is_set():
                t, p = recv_frame(sock)
                if t is None:
                    break
                if t == MSG_VIDEO:
                    continue
                inbox.put((t, p))
        except Exception:
            pass

    threading.Thread(target=reader, daemon=True).start()

    print("[请求] LIST_WINDOWS")
    t0 = time.time()
    send_frame(sock, MSG_LIST_WINDOWS)

    windows = None
    deadline = time.time() + 5
    while time.time() < deadline:
        try:
            t, p = inbox.get(timeout=0.3)
        except queue.Empty:
            continue
        if t == MSG_WINDOW_LIST:
            windows = decode_windows(p)
            break

    if windows is None:
        print("!! 5 秒内没收到 WINDOW_LIST")
        stop.set()
        return 1

    print(f"[回包] {len(windows)} 个窗口，耗时 {(time.time()-t0)*1000:.0f}ms\n")
    for i, w in enumerate(windows):
        mark = "*" if w["fg"] else " "
        mini = " [最小化]" if w["min"] else ""
        print(f"{mark} {i:2d}. {w['title']}")
        print(f"        {w['proc'] or '?'}  hwnd=0x{w['hwnd']:08X}{mini}")

    if not windows:
        print("!! 清单是空的，可能是枚举过滤条件太严")
        stop.set()
        return 1

    if target is not None:
        if not 0 <= target < len(windows):
            print(f"!! 序号越界，只有 {len(windows)} 个")
            stop.set()
            return 1
        w = windows[target]
        print(f"\n[切换] → {w['title']}  hwnd=0x{w['hwnd']:08X}")
        send_frame(sock, MSG_ACTIVATE_WINDOW, struct.pack(">I", w["hwnd"]))
        time.sleep(1.0)

        # 切完再取一次清单，看前台标记有没有落到目标窗口上
        send_frame(sock, MSG_LIST_WINDOWS)
        deadline = time.time() + 5
        while time.time() < deadline:
            try:
                t, p = inbox.get(timeout=0.3)
            except queue.Empty:
                continue
            if t == MSG_WINDOW_LIST:
                after = decode_windows(p)
                fg = next((x for x in after if x["fg"]), None)
                if fg and fg["hwnd"] == w["hwnd"]:
                    print(f"[结果] 前台已经是「{fg['title']}」 PASS")
                    stop.set()
                    return 0
                print(f"[结果] 前台是「{fg['title'] if fg else '未知'}」，没切过去 FAIL")
                stop.set()
                return 1

        print("[结果] 切完没拿到复核清单 FAIL")
        stop.set()
        return 1

    stop.set()
    print("\nPASS 窗口清单链路通")
    return 0


if __name__ == "__main__":
    sys.exit(main())
