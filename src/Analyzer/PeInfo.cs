using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PortableKit.Analyzer
{
    /// <summary>
    /// 极简 PE 解析器：只取分析需要的信息（架构、导入表、导出表、节、签名、版本资源、字符串）。
    /// 纯手写、零第三方依赖 —— 便携工具自身必须便携。
    /// </summary>
    public class PeInfo
    {
        public bool IsValid;
        public string Error = "";
        public bool Is64Bit;
        public bool IsDotNet;
        public ushort Machine;
        public bool HasSignature;
        public bool RequireAdmin;
        public bool HasManifest;
        public List<string> Imports = new List<string>();       // "advapi32.dll!CreateServiceW"
        public List<string> ImportedDlls = new List<string>();
        public List<string> Exports = new List<string>();
        public List<string> Sections = new List<string>();
        public HashSet<string> Strings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string FileVersion = "";
        public string ProductName = "";
        public string CompanyName = "";
        public string FileDescription = "";
        public string OriginalFilename = "";
        public long FileSize;

        // ── 内部：节表 (VirtualAddress, Span, RawPointer)
        struct Sec { public uint Va, Span, Raw; }
        readonly List<Sec> _secs = new List<Sec>();
        long[] _rvaCacheKeys = new long[0];

        // ════════════════ 解析入口 ════════════════

        public static PeInfo Parse(string path, bool extractStrings = true)
        {
            var info = new PeInfo();
            info.ParseCore(path, extractStrings);
            return info;
        }

        void ParseCore(string path, bool extractStrings)
        {
            var info = this;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) { info.Error = "文件不存在"; return; }
                info.FileSize = fi.Length;

                ReadVersionInfo(path, info);

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length < 0x40) { info.Error = "文件过小，非 PE"; return; }
                    if (br.ReadUInt16() != 0x5A4D) { info.Error = "无 MZ 头"; return; }

                    fs.Position = 0x3C;
                    int peOff = br.ReadInt32();
                    if (peOff <= 0 || peOff + 24 > fs.Length) { info.Error = "PE 头越界"; return; }

                    fs.Position = peOff;
                    if (br.ReadUInt32() != 0x00004550) { info.Error = "无 PE 签名"; return; }

                    info.Machine = br.ReadUInt16();
                    br.ReadUInt16();                       // NumberOfSections，稍后读
                    fs.Position = peOff + 6;
                    int numSections = br.ReadUInt16();
                    fs.Position = peOff + 20;
                    int optSize = br.ReadUInt16();

                    int optOff = peOff + 24;
                    fs.Position = optOff;
                    ushort magic = br.ReadUInt16();
                    info.Is64Bit = (magic == 0x20B);

                    // 数据目录
                    int ddOff = optOff + (info.Is64Bit ? 112 : 96);
                    uint exportRva = 0, importRva = 0, secDirRva = 0, secDirSize = 0, comRva = 0, comSize = 0;
                    if (ddOff + 15 * 8 <= fs.Length)
                    {
                        fs.Position = ddOff; exportRva = br.ReadUInt32(); br.ReadUInt32();
                        fs.Position = ddOff + 8; importRva = br.ReadUInt32(); br.ReadUInt32();
                        fs.Position = ddOff + 4 * 8; secDirRva = br.ReadUInt32(); secDirSize = br.ReadUInt32();
                        fs.Position = ddOff + 14 * 8; comRva = br.ReadUInt32(); comSize = br.ReadUInt32();
                    }
                    info.HasSignature = (secDirRva != 0 && secDirSize != 0);
                    info.IsDotNet = (comRva != 0 && comSize != 0);

                    // 节表
                    int secOff = optOff + optSize;
                    for (int i = 0; i < numSections; i++)
                    {
                        long p = secOff + i * 40L;
                        if (p + 40 > fs.Length) break;
                        fs.Position = p;
                        var nameBytes = br.ReadBytes(8);
                        string name = Encoding.ASCII.GetString(nameBytes).TrimEnd('\0');
                        uint vsize = br.ReadUInt32();
                        uint vaddr = br.ReadUInt32();
                        uint rawSize = br.ReadUInt32();
                        uint rawPtr = br.ReadUInt32();
                        info.Sections.Add(name);
                        _secs.Add(new Sec { Va = vaddr, Span = Math.Max(vsize, rawSize), Raw = rawPtr });
                    }

                    if (importRva != 0) ParseImports(fs, br, importRva, info);
                    if (exportRva != 0) ParseExports(fs, br, exportRva, info);

                    if (info.ImportedDlls.Exists(d => d.IndexOf("mscoree", StringComparison.OrdinalIgnoreCase) >= 0))
                        info.IsDotNet = true;
                }

                if (extractStrings) ExtractStrings(path, info);
                DetectManifest(info);
                info.IsValid = true;
            }
            catch (Exception ex) { info.Error = ex.Message; }
        }

        /// <summary>
        /// 从字符串里判断清单（manifest）要求的执行级别。
        /// 不解析资源树——字符串里几乎总会残留 requestedExecutionLevel，
        /// 用它判断既省事又够准。
        /// </summary>
        static void DetectManifest(PeInfo info)
        {
            bool hasManifest = false;
            foreach (var s in info.Strings)
            {
                if (s.IndexOf("requestedExecutionLevel", StringComparison.OrdinalIgnoreCase) >= 0)
                    hasManifest = true;
                if (s.IndexOf("requireAdministrator", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    info.RequireAdmin = true;
                    break;
                }
                // 同一行里可能出现 level="requireAdministrator"
                if (s.IndexOf("level=\"highestAvailable\"", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    info.RequireAdmin = true;
                    break;
                }
            }
            info.HasManifest = hasManifest || info.RequireAdmin;
        }

        static void ReadVersionInfo(string path, PeInfo info)
        {
            try
            {
                var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                info.FileVersion = vi.FileVersion ?? "";
                info.ProductName = vi.ProductName ?? "";
                info.CompanyName = vi.CompanyName ?? "";
                info.FileDescription = vi.FileDescription ?? "";
                info.OriginalFilename = vi.OriginalFilename ?? "";
            }
            catch { }
        }

        // ════════════════ RVA → 文件偏移 ════════════════

        long RvaToOff(uint rva)
        {
            for (int i = 0; i < _secs.Count; i++)
            {
                var s = _secs[i];
                if (rva >= s.Va && rva < s.Va + s.Span)
                    return (long)s.Raw + (rva - s.Va);
            }
            return -1;
        }

        string ReadCStr(FileStream fs, BinaryReader br, uint rva)
        {
            long off = RvaToOff(rva);
            if (off < 0 || off >= fs.Length) return null;
            long save = fs.Position;
            try
            {
                fs.Position = off;
                var sb = new StringBuilder(64);
                for (int i = 0; i < 256; i++)
                {
                    if (fs.Position >= fs.Length) break;
                    int b = fs.ReadByte();
                    if (b <= 0) break;
                    sb.Append((char)b);
                }
                return sb.ToString();
            }
            catch { return null; }
            finally { fs.Position = save; }
        }

        // ════════════════ 导入表 ════════════════

        void ParseImports(FileStream fs, BinaryReader br, uint importRva, PeInfo info)
        {
            long baseOff = RvaToOff(importRva);
            if (baseOff < 0) return;

            int entrySize = 20;
            for (int i = 0; i < 1024; i++)
            {
                long pos = baseOff + i * entrySize;
                if (pos + entrySize > fs.Length) break;
                fs.Position = pos;
                uint oft = br.ReadUInt32();
                br.ReadUInt32();                 // TimeDateStamp
                br.ReadUInt32();                 // ForwarderChain
                uint nameRva = br.ReadUInt32();
                uint ft = br.ReadUInt32();

                if (oft == 0 && nameRva == 0 && ft == 0) break;

                string dll = ReadCStr(fs, br, nameRva);
                if (string.IsNullOrEmpty(dll)) continue;
                info.ImportedDlls.Add(dll);

                long thunkOff = RvaToOff(oft != 0 ? oft : ft);
                if (thunkOff < 0) continue;

                long save = fs.Position;
                fs.Position = thunkOff;
                for (int k = 0; k < 4096; k++)
                {
                    if (fs.Position + (info.Is64Bit ? 8 : 4) > fs.Length) break;
                    ulong val = info.Is64Bit ? br.ReadUInt64() : br.ReadUInt32();
                    if (val == 0) break;

                    bool byOrdinal = info.Is64Bit
                        ? (val & 0x8000000000000000UL) != 0
                        : (val & 0x80000000UL) != 0;
                    if (byOrdinal) continue;

                    string fn = ReadCStr(fs, br, (uint)(val & 0x7FFFFFFF));
                    if (!string.IsNullOrEmpty(fn))
                        info.Imports.Add(dll.ToLowerInvariant() + "!" + fn);
                    else
                        fs.Position = thunkOff + (k + 1) * (info.Is64Bit ? 8 : 4);
                }
                fs.Position = save;
            }
        }

        // ════════════════ 导出表 ════════════════

        void ParseExports(FileStream fs, BinaryReader br, uint exportRva, PeInfo info)
        {
            long baseOff = RvaToOff(exportRva);
            if (baseOff < 0 || baseOff + 40 > fs.Length) return;
            try
            {
                fs.Position = baseOff + 24;
                uint numNames = br.ReadUInt32();
                fs.Position = baseOff + 32;
                uint namesRva = br.ReadUInt32();
                long namesOff = RvaToOff(namesRva);
                if (namesOff < 0) return;

                long limit = Math.Min(numNames, 8192u);
                for (uint i = 0; i < limit; i++)
                {
                    long p = namesOff + i * 4;
                    if (p + 4 > fs.Length) break;
                    fs.Position = p;
                    uint nrva = br.ReadUInt32();
                    string n = ReadCStr(fs, br, nrva);
                    if (!string.IsNullOrEmpty(n)) info.Exports.Add(n);
                }
            }
            catch { }
        }

        // ════════════════ 字符串提取 ════════════════

        public static void ExtractStrings(string path, PeInfo info, int maxScanMB = 160)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int len = (int)Math.Min(fs.Length, (long)maxScanMB * 1024 * 1024);
                    var buf = new byte[len];
                    int read = 0;
                    while (read < len)
                    {
                        int n = fs.Read(buf, read, len - read);
                        if (n <= 0) break;
                        read += n;
                    }

                    var sb = new StringBuilder(64);
                    // ASCII
                    for (int i = 0; i < read; i++)
                    {
                        byte b = buf[i];
                        if (b >= 0x20 && b < 0x7F) sb.Append((char)b);
                        else Flush(sb, info, 8);
                        if (sb.Length > 512) Flush(sb, info, 8);
                    }
                    Flush(sb, info, 8);

                    // UTF-16LE：逐字节滑动起点（有效字符后跳 2 字节），兼容奇数字节偏移处的宽字符串
                    sb.Length = 0;
                    for (int i = 0; i + 1 < read; i++)
                    {
                        char c = (char)(buf[i] | (buf[i + 1] << 8));
                        if (c >= 0x20 && c < 0x7E)
                        {
                            sb.Append(c);
                            i++; // 消耗低/高两个字节，下一轮从 i+1 继续
                        }
                        else Flush(sb, info, 6);
                        if (sb.Length > 512) Flush(sb, info, 6);
                    }
                    Flush(sb, info, 6);
                }
            }
            catch { }
        }

        static void Flush(StringBuilder sb, PeInfo info, int minLen)
        {
            if (sb.Length >= minLen) info.Strings.Add(sb.ToString());
            sb.Length = 0;
        }

        // ════════════════ 查询辅助 ════════════════

        public List<string> FindStrings(params string[] keywords)
        {
            var hits = new List<string>();
            foreach (var s in Strings)
            {
                for (int i = 0; i < keywords.Length; i++)
                {
                    if (s.IndexOf(keywords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hits.Add(s);
                        break;
                    }
                }
                if (hits.Count > 200) break;
            }
            return hits;
        }

        public bool ImportsAny(params string[] funcs)
        {
            for (int i = 0; i < funcs.Length; i++)
            {
                string f = funcs[i];
                for (int k = 0; k < Imports.Count; k++)
                {
                    int bang = Imports[k].IndexOf('!');
                    if (bang < 0) continue;
                    if (string.Equals(Imports[k].Substring(bang + 1), f, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        public bool ImportsDll(string dll)
        {
            for (int i = 0; i < ImportedDlls.Count; i++)
                if (ImportedDlls[i].IndexOf(dll, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        public bool HasExport(string name)
        {
            for (int i = 0; i < Exports.Count; i++)
                if (string.Equals(Exports[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}

