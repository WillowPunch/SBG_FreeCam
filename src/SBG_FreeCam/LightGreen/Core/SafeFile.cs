using System;
using System.IO;
using System.Text;

namespace LightGreen.Core
{
    /// <summary>
    /// Reading and writing LightGreen's own files. Reads are capped in size, so a wrong or huge file is refused instead
    /// of freezing the game while it's read. Writes go to a file beside the real one first and then take its place, so
    /// a crash or power cut mid-write leaves the old file whole rather than a cut-off one.
    /// </summary>
    internal static class SafeFile
    {
        /// <summary>The most a settings file (presets, filters) may be.</summary>
        internal const long MaxSettingsBytes = 4L * 1024 * 1024;

        /// <summary>The most a .cube file may be: a 129-point cube, the largest LightGreen reads, is about 60 MB.</summary>
        internal const long MaxCubeBytes = 96L * 1024 * 1024;

        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        /// <summary>The whole file as text. Throws <see cref="InvalidDataException"/> when it's over <paramref name="maxBytes"/>.</summary>
        internal static string ReadText(string path, long maxBytes)
        {
            using (StreamReader reader = OpenText(path, maxBytes)) return reader.ReadToEnd();
        }

        /// <summary>The file for reading line by line, size-checked on the opened stream and bounded while reading.</summary>
        internal static StreamReader OpenText(string path, long maxBytes)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            try
            {
                if (stream.CanSeek && stream.Length > maxBytes)
                    throw TooBig(stream.Length, maxBytes);
                return new StreamReader(new BoundedStream(stream, maxBytes), Encoding.UTF8, true, 1 << 16);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static InvalidDataException TooBig(long length, long maxBytes) =>
            new InvalidDataException($"the file is {length / (1024.0 * 1024.0):0.#} MB; LightGreen reads files up to {maxBytes / (1024 * 1024)} MB");

        /// <summary>Read-only stream wrapper that stops a growing file or special stream from exceeding <see cref="_max"/> bytes.</summary>
        private sealed class BoundedStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _max;
            private long _read;

            internal BoundedStream(Stream inner, long max)
            {
                _inner = inner;
                _max = max;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _read; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = _inner.Read(buffer, offset, count);
                if (n > 0)
                {
                    _read += n;
                    if (_read > _max) throw TooBig(_read, _max);
                }
                return n;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>Writes the file whole or not at all: to "<paramref name="path"/>.tmp" first, which then replaces it.</summary>
        internal static void WriteText(string path, string text)
        {
            string temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, text, Utf8);
                if (!File.Exists(path))
                {
                    File.Move(temp, path);
                    return;
                }
                try
                {
                    File.Replace(temp, path, null);
                }
                catch (Exception e) when (e is PlatformNotSupportedException || e is IOException || e is UnauthorizedAccessException)
                {
                    // Some file systems can't swap files in one step: copy over instead (the temp file is complete).
                    File.Copy(temp, path, true);
                    TryDelete(temp);
                }
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup of the temporary file.
            }
        }
    }
}
