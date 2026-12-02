"""只做语音相关验证：起识别、截图看浮窗、停止、收结果。"""

import json
import socket
import struct
import subprocess
import sys
import time

TCP_PORT = 47821
SHOT = r"E:\workbuddy\2026-12-02-08-05-46\minict\tools\overlay-shot.png"


def frame(mtype, payload=b""):
    return b"MC" + bytes([mtype]) + struct.pack(">I", len(payload)) + payload


def read_frame(sock):
    header = b""
    while len(header) < 7:
        chunk = sock.recv(7 - len(header))
        if not chunk:
            return None, None
        header += chunk
    mtype = header[2]
    length = struct.unpack(">I", header[3:7])[0]
    payload = b""
    while len(payload) < length:
        chunk = sock.recv(min(65536, length - len(payload)))
        if not chunk:
            return None, None
        payload += chunk
    return mtype, payload


def grab(name):
    ps = (
        "Add-Type -AssemblyName System.Windows.Forms,System.Drawing;"
        "$b=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds;"
        "$bmp=New-Object System.Drawing.Bitmap $b.Width,$b.Height;"
        "$g=[System.Drawing.Graphics]::FromImage($bmp);"
        "$g.CopyFromScreen($b.Location,[System.Drawing.Point]::Empty,$b.Size);"
        f"$bmp.Save('{name}',[System.Drawing.Imaging.ImageFormat]::Png);"
    )
    subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, timeout=30)


def main():
    s = socket.create_connection(("127.0.0.1", TCP_PORT), timeout=5)
    s.sendall(frame(0x01, json.dumps({"device": "probe", "ver": 1}).encode()))
    read_frame(s)

    print("发送 VOICE_START")
    s.sendall(frame(0x30))

    # 等浮窗和动画跑起来
    time.sleep(1.6)
    grab(SHOT)
    print("已截图:", SHOT)

    print("发送 VOICE_STOP")
    s.sendall(frame(0x31))

    s.settimeout(6)
    t0 = time.time()
    names = {0x32: "PARTIAL", 0x33: "FINAL", 0x34: "ERROR"}
    while time.time() - t0 < 6:
        try:
            mtype, payload = read_frame(s)
        except socket.timeout:
            break
        if mtype is None:
            break
        if mtype in names:
            print("  %s: %s" % (names[mtype], payload.decode("utf-8", "replace")))
            if mtype in (0x33, 0x34):
                break

    # 停止后 1.2 秒再截一张，确认浮窗已经淡出
    time.sleep(1.2)
    grab(SHOT.replace(".png", "-after.png"))
    print("停止后截图:", SHOT.replace(".png", "-after.png"))

    s.close()


if __name__ == "__main__":
    main()
