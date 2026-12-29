using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PortableKit.Common;

namespace PortableKit.Packer
{
    /// <summary>
    /// 解包引擎：按安装器类型选择最优策略，逐级降级。
    /// 所有外部工具路径由 ToolLocator 提供，不硬编码盘符。
    /// </summary>
    public class Unpacker
    {
        public class Result
        {
            public bool Success;
            public string Method = "";
            public string OutputDir = "";
            public string Log = "";
            public int FileCount;
            public long TotalBytes;
            public List<string> Warnings = new List<string>();
        }

        readonly string _toolDir;
        readonly Action<string> _log;

        public Unpacker(string toolDir, Action<string> log = null)
        {
            _toolDir = toolDir;
            _log = log ?? (s => { });
        }

        public Result Unpack(string installerPath, string outDir, string detectedType)
        {
            var r = new Result { OutputDir = outDir };
            var sb = new StringBuilder();
            Directory.CreateDirectory(outDir);

            string ext = Path.GetExtension(installerPath).ToLowerInvariant();

            // ── 按类型排序尝试
            var plan = new List<string>();

            if (ext == ".msi")
                plan.AddRange(new[] { "msi-admin", "msi-extract", "7z" });
            else if (ext == ".msix" || ext == ".appx")
                plan.Add("zip");
            else if (detectedType != null && detectedType.Contains("Inno"))
                plan.AddRange(new[] { "inno", "7z", "msi-extract" });
            else if (detectedType != null && detectedType.Contains("NSIS"))
                plan.AddRange(new[] { "7z", "inno" });
            else if (detectedType != null && (detectedType.Contains("MSI") || detectedType.Contains("WiX")))
                plan.AddRange(new[] { "msi-extract", "7z", "inno" });
            else
                plan.AddRange(new[] { "7z", "inno", "msi-extract" });

            foreach (var method in plan)
            {
                _log("尝试解包方式：" + method);
                var mr = RunMethod(method, installerPath, outDir);
                sb.AppendLine("── " + method + " ──");
                sb.AppendLine(mr.Log);

                // 失败则清空输出，换下一种方式
                // 注意：解出 0 字节的"成功"也算失败——下载器壳常内嵌空 zip 占位结构
                if (mr.Success && mr.FileCount > 0 && mr.TotalBytes > 0)
                {
                    r.Success = true;
                    r.Method = mr.Method;
                    r.Warnings = mr.Warnings;
                    r.Log = sb.ToString();
                    CountFiles(outDir, r);
                    return r;
                }
                // 失败则清空输出，换下一种方式
                SafeCleanDir(outDir);
            }

            r.Log = sb.ToString();
            return r;
        }

        Result RunMethod(string method, string installer, string outDir)
        {
            switch (method)
            {
                case "inno": return UnpackInno(installer, outDir);
                case "7z": return Unpack7z(installer, outDir);
                case "msi-admin": return UnpackMsiAdmin(installer, outDir);
                case "msi-extract": return UnpackMsiExtract(installer, outDir);
                case "zip": return UnpackZip(installer, outDir);
                default: return new Result { Success = false, Log = "未知方式" };
            }
        }

        // ───────── Inno Setup ─────────
        Result UnpackInno(string installer, string outDir)
        {
            var r = new Result { Method = "Inno Setup (innoextract)" };
            string exe = Path.Combine(_toolDir, "innoextract.exe");
            if (!File.Exists(exe)) { r.Log = "缺少 innoextract.exe"; return r; }

            var res = Proc.Run(exe, "-e -s -d \"" + outDir + "\" \"" + installer + "\"", 180000);
            r.Log = res.StdOut + res.StdErr;

            // innoextract 输出 app\ 目录
            string appDir = Path.Combine(outDir, "app");
            if (Directory.Exists(appDir))
            {
                // 把 app/ 内容提升一层
                PromoteChildren(appDir, outDir);
                try { Directory.Delete(appDir, true); } catch { }
            }

            CountFiles(outDir, r);
            // 必须以进程退出码为准：非零退出说明只解出了部分文件，不能当成完整成功
            r.Success = res.ExitCode == 0 && r.FileCount > 0;
            if (res.ExitCode != 0)
            {
                r.Log += "\n退出码 " + res.ExitCode;
                string combined = res.StdOut + res.StdErr;
                if (combined.Contains("Unexpected setup data version") ||
                    combined.Contains("Stream error while parsing setup headers"))
                {
                    r.Log += "\n[提示] 安装包使用了较新的 Inno Setup 版本，当前 bin\\innoextract.exe 不支持。" +
                             "请更换为支持该版本的新版 innoextract（1.10-dev 及以上），" +
                             "并确保其运行所需的 DLL 与 exe 放在同一目录，然后重试。";
                }
            }
            return r;
        }

        // ───────── 7-Zip 通用 ─────────
        Result Unpack7z(string installer, string outDir)
        {
            return Unpack7z(installer, outDir, 0);
        }

        Result Unpack7z(string installer, string outDir, int depth)
        {
            var r = new Result { Method = "7-Zip 通用解包" };
            string exe = Path.Combine(_toolDir, "7za.exe");
            if (!File.Exists(exe)) { r.Log = "缺少 7za.exe"; return r; }
            if (depth > 4) { r.Log = "嵌套压缩层数过多，停止递归。"; return r; }

            var res = Proc.Run(exe, "x -y -o\"" + outDir + "\" \"" + installer + "\"", 180000);
            r.Log = res.StdOut + res.StdErr;

            // 7z 对某些 SFX 会产出单独的 .msi，继续递归解一层（解到独立子目录后再并入，避免覆盖内层包自身）
            var msies = Directory.GetFiles(outDir, "*.msi", SearchOption.TopDirectoryOnly);
            if (msies.Length == 1 && Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).Length < 20)
            {
                string subOut = Path.Combine(Path.GetTempPath(), "pk_msi_" + Guid.NewGuid().ToString("N"));
                try
                {
                    var inner = UnpackMsiExtract(msies[0], subOut);
                    r.Log += "\n[内层 MSI] " + inner.Log;
                    if (inner.Success)
                    {
                        PromoteChildren(subOut, outDir);
                        DeleteQuiet(msies[0]);
                    }
                }
                finally { try { if (Directory.Exists(subOut)) Directory.Delete(subOut, true); } catch { } }
            }
            // NSIS/安装器常嵌套一个 .7z：先把内层包移到独立临时子目录再递归解到 outDir，
            // 防止内层包留在 outDir 里被下一轮递归再次当成目标解开（自引用死循环）。
            var sevenzies = Directory.GetFiles(outDir, "*.7z", SearchOption.TopDirectoryOnly);
            if (sevenzies.Length == 1 && depth < 4)
            {
                string tmpDir = Path.Combine(Path.GetTempPath(), "pk_7z_" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(tmpDir);
                    string moved = Path.Combine(tmpDir, Path.GetFileName(sevenzies[0]));
                    File.Move(sevenzies[0], moved);
                    var inner7z = Unpack7z(moved, outDir, depth + 1);
                    r.Log += "\n[内层 7z] " + inner7z.Log;
                }
                catch (Exception ex) { r.Log += "\n[内层 7z] 递归失败：" + ex.Message; }
                finally { try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { } }
            }
            // NSIS 常产出 [$PLUGINSDIR]，可忽略
            try
            {
                string plug = Path.Combine(outDir, "$PLUGINSDIR");
                if (Directory.Exists(plug)) Directory.Delete(plug, true);
            }
            catch { }

            CountFiles(outDir, r);
            r.Success = res.ExitCode == 0 && r.FileCount > 0;
            if (res.ExitCode != 0)
                r.Log += "\n7-Zip 退出码 " + res.ExitCode + "：解包不完整（存在错误或损坏数据），不按成功处理。";
            return r;
        }

        // ───────── MSI 管理安装 ─────────
        Result UnpackMsiAdmin(string installer, string outDir)
        {
            var r = new Result { Method = "MSI 管理安装 (msiexec /a)" };
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string msiexec = Path.Combine(win, "System32", "msiexec.exe");

            string args = "/a \"" + installer + "\" /qn TARGETDIR=\"" + outDir + "\"";
            var res = Proc.Run(msiexec,
                args + " /L*v \"" + Path.Combine(outDir, "_msi.log") + "\"", 300000);
            r.Log = "退出码 " + res.ExitCode + "\n" + res.StdErr;
            int exitCode = res.ExitCode;

            // 管理安装最常见的失败原因是当前进程没有管理员提升（1603/1925）。
            // 用 runas 重试一次：会弹 UAC，用户点"是"后以管理员静默安装。
            if (res.ExitCode != 0)
            {
                r.Log += "\n尝试以管理员权限重试（请在弹出的 UAC 提示中点\"是\"）…";
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(msiexec, args)
                    {
                        UseShellExecute = true,
                        Verb = "runas"
                    };
                    using (var p = System.Diagnostics.Process.Start(psi))
                    {
                        if (p != null && p.WaitForExit(300000) && p.HasExited)
                        {
                            exitCode = p.ExitCode;
                            r.Log += "\n提升后退出码 " + exitCode;
                        }
                        else
                        {
                            exitCode = -1;
                            r.Log += "\n提升后超时或被取消。";
                        }
                    }
                }
                catch (Exception ex)
                {
                    exitCode = -2;
                    r.Log += "\n提升重试失败：" + ex.Message;
                }
            }

            DeleteQuiet(Path.Combine(outDir, "_msi.log"));
            CountFiles(outDir, r);
            r.Success = exitCode == 0 && r.FileCount > 0;
            if (!r.Success && exitCode != 0)
                r.Log += "\n管理安装最终退出码 " + exitCode + "，解压不完整。";
            return r;
        }

        /// <summary>
        /// 无 msiexec 可用时的兜底：把 MSI 当 OLE 复合文档抽取。
        /// 这里用 7za 尝试直接展开（部分 MSI 支持）。
        /// </summary>
        Result UnpackMsiExtract(string installer, string outDir)
        {
            var r = new Result { Method = "MSI 直接展开" };
            string exe = Path.Combine(_toolDir, "7za.exe");
            if (!File.Exists(exe)) { r.Log = "缺少 7za.exe"; return r; }

            var res = Proc.Run(exe, "x -y -o\"" + outDir + "\" \"" + installer + "\"", 180000);
            r.Log = res.StdOut + res.StdErr;
            CountFiles(outDir, r);
            r.Success = res.ExitCode == 0 && r.FileCount > 0;
            if (res.ExitCode != 0)
                r.Log += "\n7za 退出码 " + res.ExitCode + "：直接展开不完整，不按成功处理。";
            return r;
        }

        // ───────── ZIP/APPX ─────────
        Result UnpackZip(string installer, string outDir)
        {
            var r = new Result { Method = "ZIP 容器解包" };
            try
            {
                UnzipAll(installer, outDir);
                CountFiles(outDir, r);
                r.Success = r.FileCount > 0;
                r.Log = "已解压 " + r.FileCount + " 个文件";
            }
            catch (Exception ex) { r.Log = "解压失败：" + ex.Message; }
            return r;
        }

        /// <summary>
        /// 手写 ZIP 解压：不依赖 System.IO.Compression（.NET 4.5 才有，Win7 环境可能缺）。
        /// 支持 stored 与 deflate 两种压缩方式，足够处理 MSIX/APPX。
        /// </summary>
        static void UnzipAll(string zipPath, string outDir)
        {
            Directory.CreateDirectory(outDir);
            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read))
            using (var br = new BinaryReader(fs))
            {
                // 从尾部找中央目录结束标记 EOCD
                long eocd = -1;
                long scanStart = Math.Max(0, fs.Length - 66560);
                for (long p = fs.Length - 22; p >= scanStart; p--)
                {
                    fs.Position = p;
                    if (br.ReadUInt32() == 0x06054b50) { eocd = p; break; }
                }
                if (eocd < 0) throw new InvalidDataException("不是有效的 ZIP 文件");

                fs.Position = eocd + 10;
                int total = br.ReadUInt16();
                fs.Position = eocd + 16;
                uint cdOffset = br.ReadUInt32();

                fs.Position = cdOffset;
                for (int i = 0; i < total; i++)
                {
                    if (fs.Position + 46 > fs.Length) break;
                    if (br.ReadUInt32() != 0x02014b50) break;
                    br.ReadUInt16();                       // version made by
                    br.ReadUInt16();                       // version needed
                    br.ReadUInt16();                       // flags
                    ushort method = br.ReadUInt16();
                    br.ReadUInt16(); br.ReadUInt16();      // time, date
                    br.ReadUInt32();                       // crc32
                    uint compSize = br.ReadUInt32();
                    br.ReadUInt32();                       // uncompSize
                    int nameLen = br.ReadUInt16();
                    int extraLen = br.ReadUInt16();
                    int commentLen = br.ReadUInt16();
                    br.ReadUInt16(); br.ReadUInt16(); br.ReadUInt32(); // disk, attr, offset
                    uint localOffset = br.ReadUInt32();
                    string name = Encoding.UTF8.GetString(br.ReadBytes(nameLen));
                    fs.Position += extraLen + commentLen;

                    if (string.IsNullOrEmpty(name) || name.EndsWith("/")) continue;
                    if (name.StartsWith("/") || name.StartsWith("\\") || (name.Length >= 2 && name[1] == ':')) continue;

                    string target = Path.GetFullPath(Path.Combine(outDir, name.Replace('/', Path.DirectorySeparatorChar)));
                    string outFull = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!target.StartsWith(outFull, StringComparison.OrdinalIgnoreCase)) continue; // 防目录穿越
                    Directory.CreateDirectory(Path.GetDirectoryName(target));

                    long save = fs.Position;
                    fs.Position = localOffset;
                    if (br.ReadUInt32() != 0x04034b50) { fs.Position = save; continue; }
                    fs.Position = localOffset + 26;         // 本地头：定位文件名/扩展区长度
                    int lNameLen = br.ReadUInt16();
                    int lExtraLen = br.ReadUInt16();
                    fs.Position = localOffset + 30 + lNameLen + lExtraLen;

                    var data = br.ReadBytes((int)compSize);
                    using (var outFs = new FileStream(target, FileMode.Create, FileAccess.Write))
                    {
                        if (method == 0) outFs.Write(data, 0, data.Length);
                        else if (method == 8)
                        {
                            using (var ms = new MemoryStream(data))
                            using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Decompress))
                                ds.CopyTo(outFs);
                        }
                        else throw new InvalidDataException("不支持的压缩方式：" + method);
                    }
                    fs.Position = save;
                }
            }
        }

        // ───────── 辅助 ─────────

        void PromoteChildren(string src, string dst)
        {
            foreach (var f in Directory.GetFiles(src))
            {
                string target = Path.Combine(dst, Path.GetFileName(f));
                try { if (File.Exists(target)) File.Delete(target); File.Move(f, target); } catch { }
            }
            foreach (var d in Directory.GetDirectories(src))
            {
                string target = Path.Combine(dst, Path.GetFileName(d));
                try
                {
                    if (!Directory.Exists(target)) Directory.CreateDirectory(target);
                    PromoteChildren(d, target);
                    Directory.Delete(d, true);
                }
                catch { }
            }
        }

        static void SafeCleanDir(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir)) { try { File.Delete(f); } catch { } }
                foreach (var d in Directory.GetDirectories(dir)) { try { Directory.Delete(d, true); } catch { } }
            }
            catch { }
        }

        static void DeleteQuiet(string f)
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { }
        }

        static void CountFiles(string dir, Result r)
        {
            try
            {
                var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                r.FileCount = files.Length;
                long total = 0;
                foreach (var f in files) { try { total += new FileInfo(f).Length; } catch { } }
                r.TotalBytes = total;
            }
            catch { }
        }
    }
}
