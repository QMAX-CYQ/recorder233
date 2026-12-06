using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RecorderViewer
{
    internal sealed class Recording
    {
        internal int Id;
        internal uint FirstTick;
        internal uint LastTick;
        internal long? Anchor;
        internal readonly List<long> Offsets = new List<long>();
    }

    internal sealed class Sample
    {
        internal int RecordingId;
        internal uint Tick;
        internal uint Sequence;
        internal string Channel;
        internal string RawValue;
        internal double Value;
    }

    internal sealed class Channel
    {
        internal int Id;
        internal string Name;
        internal readonly SortedDictionary<int, List<Sample>> Segments =
            new SortedDictionary<int, List<Sample>>();
        public override string ToString() { return Id + "  " + Name; }
    }

    internal sealed class SequenceReport
    {
        internal long Missing;
        internal int Repeated;
        internal int Backward;
        internal readonly List<string> Examples = new List<string>();
        internal bool IsNormal { get { return Missing == 0 && Repeated == 0 && Backward == 0; } }
        internal string Summary
        {
            get { return IsNormal ? "seq 正常" : "seq 检查：缺号 " + Missing + "，重复 " + Repeated + "，倒退 " + Backward; }
        }
    }

    [Flags]
    internal enum LogLevel { Error = 1, Warning = 2, Info = 4, All = Error | Warning | Info }

    internal sealed class LogData
    {
        private const string Prefix = @"^(?:(?<clock>[0-9]{4}-[0-9]{2}:[0-9]{2}:[0-9]{2}|[0-9]+) )?WAVE,";
        private static readonly Regex WaveStart = new Regex(Prefix);
        private static readonly Regex Wave = new Regex(Prefix +
            @"([0-9]+),([0-9]+),([^,]+),([+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)$");
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly Regex LevelTag = new Regex(
            @"^\s*(?:(?:[0-9]{4}-[0-9]{2}:[0-9]{2}:[0-9]{2}|[0-9]+)\s+)?(?<level>ERROR|WARN(?:ING)?|INFO):",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal string[] SourcePaths;
        internal readonly List<Sample> Samples = new List<Sample>();
        internal readonly List<SnapshotRecord> Snapshots = new List<SnapshotRecord>();
        internal readonly List<Channel> Channels = new List<Channel>();
        internal readonly List<Recording> Recordings = new List<Recording>();
        internal string Ordinary;
        internal int OrdinaryCount;
        internal int InvalidWaveCount;
        internal long ClockOrigin;
        internal bool HasClock;

        internal static LogData Read(params string[] paths)
        {
            var inputs = LogInput.Order(paths);
            var result = new LogData { SourcePaths = inputs.Select(input => input.Path).ToArray() };
            var channels = new Dictionary<string, Channel>(StringComparer.Ordinal);
            var stamps = new Dictionary<Tuple<DateTime, string>, long?>();
            var ordinary = new StringBuilder();
            Recording recording = null;
            foreach (var source in LogInput.Lines(inputs))
            {
                var line = source.Text;
                Match match = Wave.Match(line);
                uint tick, sequence;
                double value;
                if (!match.Success ||
                    !uint.TryParse(match.Groups[1].Value, out tick) ||
                    !uint.TryParse(match.Groups[2].Value, out sequence) ||
                    !double.TryParse(match.Groups[4].Value, NumberStyles.Float, Invariant, out value) ||
                    double.IsInfinity(value) || double.IsNaN(value))
                {
                    if (WaveStart.IsMatch(line)) result.InvalidWaveCount++;
                    if (result.OrdinaryCount > 0) ordinary.AppendLine();
                    ordinary.Append(line);
                    var snapshot = SnapshotRecord.Read(line);
                    if (snapshot != null) result.Snapshots.Add(snapshot);
                    result.OrdinaryCount++;
                    continue;
                }
                if (recording == null || tick < recording.LastTick)
                {
                    recording = new Recording { Id = result.Recordings.Count + 1, FirstTick = tick };
                    result.Recordings.Add(recording);
                }
                recording.LastTick = tick;
                var stamp = match.Groups["clock"].Value;
                if (stamp.Length == 13)
                {
                    var key = Tuple.Create(source.Modified, stamp);
                    long? second;
                    if (!stamps.TryGetValue(key, out second))
                    {
                        second = ReadClockSecond(stamp, source.Modified);
                        stamps.Add(key, second);
                    }
                    if (second.HasValue) recording.Offsets.Add(second.Value + 500 - tick);
                }

                var name = match.Groups[3].Value;
                Channel channel;
                if (!channels.TryGetValue(name, out channel))
                {
                    channel = new Channel { Id = channels.Count, Name = name };
                    channels.Add(name, channel);
                    result.Channels.Add(channel);
                }
                List<Sample> segment;
                if (!channel.Segments.TryGetValue(recording.Id, out segment))
                {
                    segment = new List<Sample>();
                    channel.Segments.Add(recording.Id, segment);
                }
                var sample = new Sample { RecordingId = recording.Id, Tick = tick, Sequence = sequence,
                    Channel = name, RawValue = match.Groups[4].Value, Value = value };
                segment.Add(sample);
                result.Samples.Add(sample);
            }
            result.Ordinary = ordinary.ToString();
            foreach (var item in result.Recordings)
            {
                if (item.Offsets.Count == 0) continue;
                item.Offsets.Sort();
                item.Anchor = item.Offsets[item.Offsets.Count / 2];
                item.Offsets.Clear();
                item.Offsets.TrimExcess();
            }
            result.HasClock = result.Recordings.Count > 0 && result.Recordings.All(item => item.Anchor.HasValue);
            if (result.HasClock)
            {
                var first = result.Recordings[0];
                result.ClockOrigin = first.Anchor.Value + first.FirstTick;
            }
            return result;
        }

        internal string FilterOrdinary(LogLevel levels, string keyword, out int count)
        {
            bool filterLevels = levels != LogLevel.All;
            bool filterKeyword = !string.IsNullOrEmpty(keyword);
            if (!filterLevels && !filterKeyword)
            {
                count = OrdinaryCount;
                return Ordinary;
            }
            count = 0;
            if (levels == 0) return "";
            var matches = new StringBuilder();
            using (var reader = new StringReader(Ordinary))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (filterKeyword && line.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (filterLevels)
                    {
                        var match = LevelTag.Match(line);
                        if (!match.Success) continue;
                        string tag = match.Groups["level"].Value;
                        var level = tag.Equals("ERROR", StringComparison.OrdinalIgnoreCase) ? LogLevel.Error :
                            tag.Equals("INFO", StringComparison.OrdinalIgnoreCase) ? LogLevel.Info : LogLevel.Warning;
                        if ((levels & level) == 0) continue;
                    }
                    if (count++ > 0) matches.AppendLine();
                    matches.Append(line);
                }
            }
            return matches.ToString();
        }

        private static long? ReadClockSecond(string stamp, DateTime modified)
        {
            if (stamp.Length != 13) return null;
            DateTime? nearest = null;
            for (int year = Math.Max(1, modified.Year - 1); year <= Math.Min(9999, modified.Year + 1); year++)
            {
                DateTime candidate;
                if (DateTime.TryParseExact(year.ToString("0000", Invariant) + "-" + stamp,
                    "yyyy-MMdd-HH:mm:ss", Invariant, DateTimeStyles.None, out candidate) &&
                    (!nearest.HasValue ||
                     Math.Abs((candidate - modified).TotalSeconds) < Math.Abs((nearest.Value - modified).TotalSeconds)))
                    nearest = candidate;
            }
            return nearest.HasValue ? (long?)(nearest.Value.Ticks / TimeSpan.TicksPerMillisecond) : null;
        }

        internal SequenceReport CheckSequences()
        {
            var report = new SequenceReport();
            foreach (var channel in Channels)
                foreach (var segment in channel.Segments)
                {
                    var samples = segment.Value;
                    for (int i = 1; i < samples.Count; i++)
                    {
                        uint previous = samples[i - 1].Sequence, current = samples[i].Sequence;
                        uint step = unchecked(current - previous);
                        if (step == 1) continue;
                        if (step == 0) report.Repeated++;
                        else if (step < 0x80000000U) report.Missing += step - 1;
                        else report.Backward++;
                        if (report.Examples.Count < 8)
                            report.Examples.Add("第 " + segment.Key + " 段 · " + channel.Name +
                                " · seq " + previous + " → " + current);
                    }
                }
            return report;
        }

        internal string ClockOriginText
        {
            get { return new DateTime(ClockOrigin * TimeSpan.TicksPerMillisecond)
                .ToString("yyyy-MM-dd HH:mm:ss.fff", Invariant); }
        }

        internal void WriteCsv(string path)
        {
            if (!HasClock) throw new InvalidOperationException("有记录段缺少 RTC 时间戳，无法计算虚拟时间。");
            var columns = new Dictionary<string, int>(StringComparer.Ordinal);
            var header = new string[Channels.Count + 1];
            header[0] = "virtual_time_ms";
            foreach (var channel in Channels)
            {
                int column = channel.Id + 1;
                columns.Add(channel.Name, column);
                header[column] = "\"" + channel.Name.Replace("\"", "\"\"") + "\"";
            }

            using (var writer = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                writer.WriteLine(string.Join(",", header));
                for (int start = 0; start < Samples.Count;)
                {
                    var first = Samples[start];
                    long time = Recordings[first.RecordingId - 1].Anchor.Value + first.Tick - ClockOrigin;
                    var rows = new List<string[]>();
                    var occurrences = new int[header.Length];
                    int end = start;
                    do
                    {
                        var sample = Samples[end++];
                        int column = columns[sample.Channel];
                        int row = occurrences[column]++;
                        if (row == rows.Count)
                        {
                            var values = new string[header.Length];
                            values[0] = time.ToString(Invariant);
                            rows.Add(values);
                        }
                        rows[row][column] = sample.RawValue;
                    } while (end < Samples.Count && Samples[end].RecordingId == first.RecordingId &&
                             Samples[end].Tick == first.Tick);
                    foreach (var row in rows) writer.WriteLine(string.Join(",", row));
                    start = end;
                }
            }
        }
    }
}
