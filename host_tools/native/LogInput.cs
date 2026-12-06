using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RecorderViewer
{
    internal sealed class LogInput
    {
        private static readonly Regex Header = new Regex(
            @"^\+[-]+\+\r?\n\|\s*MAGIC\s*:\s*0x52454344\s*\|\r?\n(?:\|[^\r\n]*\|\r?\n)*?" +
            @"\|\s*SEQ\s*:\s*(?<seq>[0-9]+)\s*\|\r?\n(?:\|[^\r\n]*\|\r?\n)*?\+[-]+\+\r?\n\r?\n",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Timestamp = new Regex(
            @"^(?:[0-9]{4}-[0-9]{2}:[0-9]{2}:[0-9]{2}|[0-9]+) ");
        private static readonly Regex RecorderName = new Regex(@"^Rb([0-9]+)\.txt$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal string Path;
        internal DateTime Modified;
        private uint? sequence;
        private int contentOffset;
        private bool endsWithLf;
        private string head;
        private string tail;
        private uint fileIndex;

        internal static LogInput[] Order(IEnumerable<string> paths)
        {
            var inputs = paths.Select(System.IO.Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(Inspect).ToArray();
            if (inputs.Length == 0) throw new ArgumentException("请选择至少一个日志文件。");
            if (inputs.All(file => file.sequence.HasValue) &&
                inputs.Select(file => file.sequence.Value).Distinct().Count() == inputs.Length)
            {
                var sorted = inputs.OrderBy(file => file.sequence.Value).ToArray();
                if (sorted.Length < 2) return sorted;
                // The file creation sequence is uint32 and wraps independently of the filename index.
                uint largestGap = 0;
                int oldest = 0;
                for (int i = 0; i < sorted.Length; i++)
                {
                    int next = (i + 1) % sorted.Length;
                    uint gap = unchecked(sorted[next].sequence.Value - sorted[i].sequence.Value);
                    if (gap > largestGap)
                    {
                        largestGap = gap;
                        oldest = next;
                    }
                }
                return sorted.Skip(oldest).Concat(sorted.Take(oldest)).ToArray();
            }
            return inputs.OrderBy(file => file.Modified).ThenBy(file => file.fileIndex)
                .ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static LogInput Inspect(string path)
        {
            var file = new LogInput { Path = path, Modified = File.GetLastWriteTime(path), fileIndex = uint.MaxValue };
            var name = RecorderName.Match(System.IO.Path.GetFileName(path));
            uint number;
            if (name.Success && uint.TryParse(name.Groups[1].Value, out number)) file.fileIndex = number;
            using (var stream = File.OpenRead(path))
            {
                var prefix = new byte[512];
                int length = stream.Read(prefix, 0, prefix.Length);
                var head = Encoding.ASCII.GetString(prefix, 0, length);
                var match = Header.Match(head);
                if (match.Success && uint.TryParse(match.Groups["seq"].Value, out number))
                {
                    file.sequence = number;
                    file.contentOffset = match.Length;
                }
                file.head = head.Substring(file.contentOffset);
                int tailLength = (int)Math.Min(15, stream.Length - file.contentOffset);
                stream.Seek(-tailLength, SeekOrigin.End);
                var suffix = Encoding.ASCII.GetString(prefix, 0, stream.Read(prefix, 0, tailLength));
                file.endsWithLf = suffix.EndsWith("\n", StringComparison.Ordinal);
                // A complete timestamp fits in 14 bytes. Save the final partial line if it can fit.
                int lineStart = suffix.LastIndexOf('\n') + 1;
                if (lineStart > 0 || tailLength < 15) file.tail = suffix.Substring(lineStart);
            }
            return file;
        }

        private bool CanJoin(LogInput next)
        {
            if (!sequence.HasValue || !next.sequence.HasValue ||
                unchecked(next.sequence.Value - sequence.Value) != 1) return false;
            if (endsWithLf || !Timestamp.IsMatch(next.head)) return true;
            // Digits at the start of the new file can be the rest of a timestamp.
            return !string.IsNullOrEmpty(tail) && Timestamp.Match(tail + next.head).Length > tail.Length;
        }

        internal sealed class Line
        {
            internal string Text;
            internal DateTime Modified;
        }

        internal static IEnumerable<Line> Lines(LogInput[] inputs)
        {
            for (int start = 0; start < inputs.Length;)
            {
                int end = start + 1;
                while (end < inputs.Length && inputs[end - 1].CanJoin(inputs[end])) end++;
                using (var stream = new JoinedStream(inputs, start, end))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        yield return new Line { Text = line, Modified = stream.Modified };
                }
                start = end;
            }
        }

        // Present adjacent rotated logs as one byte stream, skipping only their repeated file headers.
        private sealed class JoinedStream : Stream
        {
            private readonly LogInput[] inputs;
            private readonly int end;
            private int index;
            private FileStream current;

            internal JoinedStream(LogInput[] inputs, int start, int end)
            {
                this.inputs = inputs;
                this.end = end;
                index = start;
                current = File.OpenRead(inputs[index].Path);
            }

            internal DateTime Modified { get { return inputs[index].Modified; } }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                while (true)
                {
                    int read = current.Read(buffer, offset, count);
                    if (read != 0 || count == 0 || index + 1 == end) return read;
                    current.Dispose();
                    current = File.OpenRead(inputs[++index].Path);
                    current.Position = inputs[index].contentOffset;
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) current.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}