using System;
using System.IO;
using System.IO.Compression;

namespace MinictSetup
{
    /// <summary>
    /// 内嵌在安装包尾部的发布产物。
    ///
    /// 布局：`[MinictSetup.exe][payload.zip][magic "MCTS" 4B][payload 长度 8B]`
    ///
    /// 为什么要把长度写在**文件末尾**：安装器得先知道自己有多长才能算出数据起点，
    /// 而 PE 头里没有这个信息。故意写小端不写大端——这是在 Windows 上，本地字节序没人会看错。
    /// </summary>
    internal static class Payload
    {
        private static readonly byte[] Magic = { (byte)'M', (byte)'C', (byte)'T', (byte)'S' };
        private const int FooterSize = 12;

        public static long Start { get; private set; }
        public static long Length { get; private set; }

        public static string ExePath
        {
            get
            {
                // 用 MainModule 而不是 Assembly.Location：后者在 shadow copy 下会指向别的目录
                return System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            }
        }

        /// <summary>自身尾部是否带着发布产物。返回 false 说明这个 exe 是装完后的程序，不是安装包。</summary>
        public static bool TryLocate()
        {
            try
            {
                using (var fs = new FileStream(ExePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < FooterSize) return false;

                    fs.Seek(-FooterSize, SeekOrigin.End);
                    var buf = new byte[FooterSize];
                    if (fs.Read(buf, 0, FooterSize) != FooterSize) return false;

                    for (int i = 0; i < Magic.Length; i++)
                        if (buf[i] != Magic[i]) return false;

                    long len = BitConverter.ToInt64(buf, Magic.Length);
                    if (len <= 0 || len > fs.Length - FooterSize) return false;

                    Start = fs.Length - FooterSize - len;
                    Length = len;
                    return Start > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 打开 payload 里的 zip。
        ///
        /// 必须包一层 RangeStream：ZipArchive 会按中央目录记录的**绝对偏移**去 seek，
        /// 如果直接把整个 exe 丢给它，偏移全部错位，读到的是 PE 头。
        /// </summary>
        public static ZipArchive OpenZip()
        {
            var fs = new FileStream(ExePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                var range = new RangeStream(fs, Start, Length);
                return new ZipArchive(range, ZipArchiveMode.Read, false);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        /// <summary>解压前先算一下总解压大小，用来检查磁盘够不够、算进度。</summary>
        public static long TotalUncompressedSize()
        {
            long total = 0;
            using (var zip = OpenZip())
            {
                foreach (var e in zip.Entries)
                {
                    if (!string.IsNullOrEmpty(e.Name)) total += e.Length;
                }
            }
            return total;
        }
    }

    /// <summary>把一个文件的一段当作独立流看。只读、可 seek，够 ZipArchive 用。</summary>
    internal sealed class RangeStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _start;
        private readonly long _length;
        private long _pos;

        public RangeStream(Stream inner, long start, long length)
        {
            _inner = inner;
            _start = start;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get { return _pos; }
            set
            {
                if (value < 0 || value > _length) throw new ArgumentOutOfRangeException(nameof(value));
                _pos = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long left = _length - _pos;
            if (left <= 0) return 0;
            if (count > left) count = (int)left;

            _inner.Position = _start + _pos;
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) _pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin: target = offset; break;
                case SeekOrigin.Current: target = _pos + offset; break;
                default: target = _length + offset; break;
            }
            if (target < 0 || target > _length)
                throw new IOException("seek 越界");
            _pos = target;
            return _pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
