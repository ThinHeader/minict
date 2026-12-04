"""
把被控端打成单文件安装包：`MinictSetup-<版本>-win64.exe`。

产物结构：
    [MinictSetup.exe 约 100KB][payload.zip 约 233MB][magic "MCTS"][payload 长度 8B]

安装器用的是 .NET Framework 4.7.2（Win10 1709+ / Win11 全系内置），
所以目标机不需要装 .NET 8 运行时，也不需要管理员权限。

用法：
    python tools/build_setup.py                 # 重新发布 + 打包
    python tools/build_setup.py --skip-publish  # 用已有 out/publish，只打包
"""

import os
import shutil
import struct
import subprocess
import sys
import time
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PUBLISH = ROOT / "out" / "publish"
SETUP_BIN = ROOT / "pc" / "MinictSetup" / "bin" / "Release" / "MinictSetup.exe"
OUT_DIR = ROOT / "out"
VERSION = "1.0.10"
MAGIC = b"MCTS"

IGNORE_NAMES = {".DS_Store", "Thumbs.db"}


def run(cmd, cwd=None):
    print("$", " ".join(cmd))
    r = subprocess.run(cmd, cwd=cwd, shell=False)
    if r.returncode != 0:
        sys.exit(f"!! 命令失败，退出码 {r.returncode}")


def publish():
    print("[1/4] 发布被控端（self-contained win-x64）")
    if PUBLISH.exists():
        shutil.rmtree(PUBLISH, ignore_errors=True)
    run([
        "dotnet", "publish", "-c", "Release", "-r", "win-x64",
        "--self-contained", "true",
        "-p:PublishSingleFile=false",
        "-p:DebugType=none",
        "-o", str(PUBLISH),
    ], cwd=ROOT / "pc" / "MinictAgent")


def check_publish():
    exe = PUBLISH / "MinictAgent.exe"
    model = PUBLISH / "models" / "sense-voice" / "model.int8.onnx"
    for f in (exe, model):
        if not f.exists():
            sys.exit(f"!! 缺少 {f}\n   先跑一次不带 --skip-publish 的构建")

    total = 0
    for dirpath, _, filenames in os.walk(PUBLISH):
        for name in filenames:
            try:
                total += (Path(dirpath) / name).stat().st_size
            except OSError:
                pass
    return total, model.stat().st_size


def build_setup_binary():
    print("[2/4] 编译安装器（net472，目标机免装运行时）")
    run(["dotnet", "build", "-c", "Release"], cwd=ROOT / "pc" / "MinictSetup")
    if not SETUP_BIN.exists():
        sys.exit(f"!! 没找到 {SETUP_BIN}")
    return SETUP_BIN.stat().st_size


def build_payload():
    print("[3/4] 压缩发布产物")
    tmp = OUT_DIR / "payload.tmp.zip"
    if tmp.exists():
        tmp.unlink()

    t0 = time.time()
    count = 0
    with zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for dirpath, _, filenames in os.walk(PUBLISH):
            for name in filenames:
                if name in IGNORE_NAMES:
                    continue
                full = Path(dirpath) / name
                rel = full.relative_to(PUBLISH).as_posix()
                z.write(full, rel)
                count += 1

    size = tmp.stat().st_size
    print(f"      {count} 个文件 → {size/1e6:.1f} MB（耗时 {time.time()-t0:.0f}s）")
    return tmp, size


def assemble(payload_path, payload_size, setup_size):
    print("[4/4] 拼接成单文件安装包")
    final = OUT_DIR / f"MinictSetup-{VERSION}-win64.exe"
    if final.exists():
        final.unlink()

    with open(final, "wb") as out:
        with open(SETUP_BIN, "rb") as f:
            shutil.copyfileobj(f, out, 1024 * 1024)
        with open(payload_path, "rb") as f:
            shutil.copyfileobj(f, out, 1024 * 1024)
        out.write(MAGIC + struct.pack("<q", payload_size))

    # 自检：按安装器的读法反向定位一次，位置不对的话装到一半才会炸
    total = final.stat().st_size
    with open(final, "rb") as f:
        f.seek(-12, os.SEEK_END)
        footer = f.read(12)
        if footer[:4] != MAGIC:
            sys.exit("!! 自检失败：尾部魔数不对")
        length = struct.unpack("<q", footer[4:])[0]
        start = total - 12 - length
        if start != setup_size:
            sys.exit(f"!! 自检失败：payload 起点 {start} != 安装器大小 {setup_size}")

    return final, total


def main():
    skip_publish = "--skip-publish" in sys.argv

    if not skip_publish:
        publish()
    else:
        print("[1/4] 跳过发布，用现有 out/publish")

    app_size, model_size = check_publish()
    print(f"      发布产物 {app_size/1e6:.0f} MB（其中语音模型 {model_size/1e6:.0f} MB）")

    setup_size = build_setup_binary()
    payload_path, payload_size = build_payload()
    final, total = assemble(payload_path, payload_size, setup_size)

    payload_path.unlink()

    print()
    print("=" * 56)
    print(f"  安装包  {final.name}")
    print(f"  大小    {total/1e6:.1f} MB")
    print(f"  位置    {final}")
    print("=" * 56)
    print(f"  安装器本体只有 {setup_size/1024:.0f} KB，其余是压缩后的程序与模型")
    print("  目标机不需要 .NET 8 运行时，Win10 1709+ / Win11 直接双击")
    return 0


if __name__ == "__main__":
    sys.exit(main())
