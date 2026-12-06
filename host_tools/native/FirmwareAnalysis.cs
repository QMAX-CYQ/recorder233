using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace RecorderViewer
{
    internal sealed class SnapshotRecord
    {
        private static readonly Regex Start = new Regex(
            @"^(?:(?<stamp>[0-9]{4}-[0-9]{2}:[0-9]{2}:[0-9]{2}|[0-9]+) )?(?<level>INFO|ERROR): \[(?<tag>[\w-]+)\] (?<data>.*)$");
        private static readonly Regex Words = new Regex(
            @"^tick=(\d+)\s+seq=(\d+)\s+ch=(\d+)\s+n=48\s+w=(\S+)\s*$");
        private static readonly Regex Fault = new Regex(@"^id=(\d+)\s+part=(\d+/\d+)\s+");
        private static readonly Regex FaultWord = new Regex(
            @"(?:^| )(?<name>msp|psp|exc_return|pc|lr|xpsr|r(?:1[0-2]|[0-9])|control|primask|basepri|faultmask|cfsr|hfsr|dfsr|afsr|bfar|mmfar|shcsr|icsr|vtor|abfsr|fpccr|reset_before|reset_after)=(?<word>[0-9A-Fa-f]{8})(?=\s|$)");
        private static readonly Regex ValidStack = new Regex(@"(?:^| )stack_valid=1(?=\s|$)");

        internal string Tag, Stamp, Tick, Sequence;
        internal int Channel;
        internal uint[] Values;
        internal string[] FaultFields;
        internal bool HasValidStack;

        internal static SnapshotRecord Read(string line)
        {
            var match = Start.Match(line);
            if (!match.Success) return null;
            var data = match.Groups["data"].Value;
            var tag = match.Groups["tag"].Value;
            var record = new SnapshotRecord { Tag = tag, Stamp = match.Groups["stamp"].Value };
            if (match.Groups["level"].Value == "INFO")
            {
                var words = Words.Match(data);
                if (!words.Success || !int.TryParse(words.Groups[3].Value, out record.Channel)) return null;
                var tokens = words.Groups[4].Value.Split('/');
                if (tokens.Length != 48) return null;
                record.Values = new uint[48];
                for (int i = 0; i < tokens.Length; i++)
                    if (tokens[i].Length != 8 || !TryHex(tokens[i], out record.Values[i])) return null;
                record.Tick = words.Groups[1].Value;
                record.Sequence = words.Groups[2].Value;
                return record;
            }
            var fault = Fault.Match(data);
            if (tag != "hardfault" || !fault.Success) return null;

            var fields = FaultWord.Matches(data).Cast<Match>().ToArray();
            if (fields.Length == 0) return null;
            record.FaultFields = fields.Select(field => field.Groups["name"].Value).ToArray();
            record.Values = fields.Select(field => uint.Parse(field.Groups["word"].Value,
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)).ToArray();
            record.HasValidStack = ValidStack.IsMatch(data);
            record.Tick = "第 " + fault.Groups[2].Value + " 段";
            record.Sequence = fault.Groups[1].Value;
            return record;
        }

        private static bool TryHex(string word, out uint value)
        {
            return uint.TryParse(word, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }
    }

    internal sealed class FirmwareConfig
    {
        public string axfPath { get; set; }
        public string snapshotSource { get; set; }
        public string powerShellPath { get; set; }
    }

    internal sealed class SnapshotSchema
    {
        public SnapshotChannel[] Channels { get; set; }
    }

    internal sealed class SnapshotChannel
    {
        public int Id { get; set; }
        public string Tag { get; set; }
        public SnapshotField[] Fields { get; set; }
    }

    internal sealed class SnapshotField
    {
        public string Source { get; set; }
        public bool Float { get; set; }
    }

    internal sealed class FirmwareAnalysis
    {
        internal string Status;
        internal AxfSymbols Axf;
        private readonly Dictionary<int, SnapshotChannel> channels = new Dictionary<int, SnapshotChannel>();

        internal SnapshotField[] FieldsFor(SnapshotRecord record)
        {
            SnapshotChannel channel;
            return channels.TryGetValue(record.Channel, out channel) && channel.Tag == record.Tag
                ? channel.Fields : null;
        }

        internal static FirmwareAnalysis Load(string directory)
        {
            var result = new FirmwareAnalysis();
            var json = new JavaScriptSerializer();
            FirmwareConfig config;
            try
            {
                string path = Path.Combine(directory, "firmware.json");
                if (!File.Exists(path))
                {
                    result.Status = "请在程序目录中配置 firmware.json";
                    return result;
                }
                config = json.Deserialize<FirmwareConfig>(File.ReadAllText(path));
                if (config == null) throw new InvalidDataException("配置应为 JSON 对象。");
            }
            catch (Exception error)
            {
                result.Status = "firmware.json 读取失败： " + error.Message;
                return result;
            }

            var messages = new List<string>();
            string axfPath = null;
            if (!string.IsNullOrWhiteSpace(config.axfPath))
            {
                try
                {
                    axfPath = Resolve(directory, config.axfPath);
                    result.Axf = AxfSymbols.Load(axfPath);
                    messages.Add("AXF " + Path.GetFileName(axfPath) + " · " + result.Axf.Count + " 个函数符号");
                }
                catch (Exception error) { messages.Add("AXF 加载失败： " + error.Message); }
            }
            else messages.Add("AXF 未配置");

            try
            {
                string path = null;
                if (!string.IsNullOrWhiteSpace(config.snapshotSource))
                    path = Resolve(directory, config.snapshotSource);
                else if (result.Axf != null)
                    path = FindSnapshotSource(axfPath);
                if (path == null) messages.Add("请配置 snapshotSource 以显示变量名");
                else
                {
                    var schema = json.Deserialize<SnapshotSchema>(ReadSnapshotSchema(directory, path, config.powerShellPath));
                    foreach (var channel in schema.Channels)
                    {
                        if (channel.Fields == null || channel.Fields.Length != 48)
                            throw new InvalidDataException("快照脚本返回的槽位数不正确。");
                        result.channels.Add(channel.Id, channel);
                    }
                    messages.Add("快照映射 " + Path.GetFileName(path) + " · " + result.channels.Count + " 个通道");
                }
            }
            catch (Exception error)
            {
                result.channels.Clear();
                messages.Add("快照映射加载失败： " + error.Message);
            }
            result.Status = string.Join("    |    ", messages);
            return result;
        }

        private static string FindSnapshotSource(string axfPath)
        {
            var folder = new DirectoryInfo(Path.GetDirectoryName(axfPath));
            while (folder.Parent != null && !folder.Name.Equals("MDK-ARM", StringComparison.OrdinalIgnoreCase))
                folder = folder.Parent;
            if (folder.Parent == null) return null;

            string tasks = Path.Combine(folder.Parent.FullName, "User", "Task");
            var matches = new[] { Path.Combine(tasks, "log_task.c"), Path.Combine(tasks, "debug_task.c") }
                .Where(path => File.Exists(path) && Regex.IsMatch(File.ReadAllText(path),
                    @"\bstatic\s+void\s+(?:log|debug)_snapshot\s*\(")).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private static string Resolve(string directory, string path)
        {
            return Path.GetFullPath(Path.Combine(directory, Environment.ExpandEnvironmentVariables(path.Trim())));
        }

        private static string ReadSnapshotSchema(string directory, string source, string shell)
        {
            var script = Path.Combine(directory, "Decode-Snapshot.ps1");
            if (!File.Exists(script)) throw new FileNotFoundException("程序目录中缺少 Decode-Snapshot.ps1。");
            if (!File.Exists(source)) throw new FileNotFoundException(source);
            if (!string.IsNullOrWhiteSpace(shell))
            {
                shell = Resolve(directory, shell);
                if (!File.Exists(shell)) throw new FileNotFoundException(shell);
            }
            else
            {
                var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "PowerShell", "7", "pwsh.exe");
                shell = File.Exists(installed) ? installed : "pwsh.exe";
            }

            using (var process = new Process { StartInfo = new ProcessStartInfo
            {
                FileName = shell,
                Arguments = "-NoLogo -NoProfile -NonInteractive -File \"" + script +
                    "\" -FirmwareSource \"" + source + "\" -AsJson",
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            } })
            {
                try { process.Start(); }
                catch (Win32Exception error)
                {
                    throw new InvalidOperationException("无法启动 PowerShell 7，请检查 powerShellPath。", error);
                }
                var output = process.StandardOutput.ReadToEndAsync();
                var diagnostic = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(20000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    throw new TimeoutException("快照脚本运行超过 20 秒。");
                }
                if (process.ExitCode != 0)
                    throw new InvalidDataException(diagnostic.GetAwaiter().GetResult().Trim());
                return output.GetAwaiter().GetResult();
            }
        }
    }

    internal sealed class AxfSymbols
    {
        private sealed class Function
        {
            internal uint Address, Size;
            internal string Name;
        }

        private readonly Function[] functions;
        internal int Count { get { return functions.Length; } }

        private AxfSymbols(Function[] functions) { this.functions = functions; }

        internal static AxfSymbols Load(string path)
        {
            var image = File.ReadAllBytes(path);
            if (image.Length < 52 || image[0] != 0x7f || image[1] != 'E' || image[2] != 'L' ||
                image[3] != 'F' || image[4] != 1 || image[5] != 1 || BitConverter.ToUInt16(image, 18) != 40)
                throw new InvalidDataException("只支持 ARM 32 位小端 ELF/AXF。");
            uint table = BitConverter.ToUInt32(image, 32);
            int entrySize = BitConverter.ToUInt16(image, 46);
            int sectionCount = BitConverter.ToUInt16(image, 48);
            if (entrySize < 40 || sectionCount == 0 || table + (long)entrySize * sectionCount > image.Length)
                throw new InvalidDataException("AXF 段表无效。");

            var result = new List<Function>();
            for (int section = 0; section < sectionCount; section++)
            {
                int header = (int)table + section * entrySize;
                if (BitConverter.ToUInt32(image, header + 4) != 2) continue;
                uint start = BitConverter.ToUInt32(image, header + 16);
                uint length = BitConverter.ToUInt32(image, header + 20);
                uint stringIndex = BitConverter.ToUInt32(image, header + 24);
                uint stride = BitConverter.ToUInt32(image, header + 36);
                if (stride < 16 || length % stride != 0 || (long)start + length > image.Length ||
                    stringIndex >= sectionCount)
                    throw new InvalidDataException("AXF 符号表无效。");

                int stringHeader = (int)table + (int)stringIndex * entrySize;
                uint stringStart = BitConverter.ToUInt32(image, stringHeader + 16);
                uint stringLength = BitConverter.ToUInt32(image, stringHeader + 20);
                if ((long)stringStart + stringLength > image.Length)
                    throw new InvalidDataException("AXF 字符串表无效。");

                int stringEnd = (int)(stringStart + stringLength);
                for (uint offset = 0; offset < length; offset += stride)
                {
                    int symbol = (int)(start + offset);
                    if ((image[symbol + 12] & 15) != 2 || BitConverter.ToUInt16(image, symbol + 14) == 0) continue;
                    uint nameOffset = BitConverter.ToUInt32(image, symbol);
                    if (nameOffset == 0 || nameOffset >= stringLength) continue;
                    int nameStart = (int)(stringStart + nameOffset);
                    int nameEnd = Array.IndexOf(image, (byte)0, nameStart, stringEnd - nameStart);
                    if (nameEnd <= nameStart) continue;
                    result.Add(new Function {
                        Address = BitConverter.ToUInt32(image, symbol + 4) & ~1u,
                        Size = BitConverter.ToUInt32(image, symbol + 8),
                        Name = Encoding.UTF8.GetString(image, nameStart, nameEnd - nameStart)
                    });
                }
            }
            if (result.Count == 0) throw new InvalidDataException("AXF 没有可用的函数符号。");
            return new AxfSymbols(result.OrderByDescending(function => function.Address).ToArray());
        }

        internal string Resolve(uint address)
        {
            address &= ~1u;
            foreach (var function in functions)
            {
                if (address < function.Address) continue;
                uint offset = address - function.Address;
                if (offset == 0 || offset < function.Size)
                    return function.Name + (offset == 0 ? "" : "+0x" + offset.ToString("X"));
            }
            return null;
        }
    }
}
