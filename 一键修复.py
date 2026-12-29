# -*- coding: utf-8 -*-
"""一键修复并隔离自检 PortableKit 的两个问题：

39【中】7-Zip / Inno / MSI 外部解包器非零退出码（损坏数据解了一半）仍按解出的文件数判成功，
        部分产物被视为完整结果，不会清空并尝试下一种解包方式。
40【中】启动器模板存在但复制失败（文件占用/读取错误）时只写日志，PackerEngine.Success 仍由
        mainExe 或跳过解包决定，界面显示绿色“完成”。

修复要点：
- 7z / inno / msi-extract 的 Result.Success 都要求 res.ExitCode == 0 且 FileCount > 0；
  msi-admin 记录重试后的最终 exitCode（提升超时/取消/异常也为非零）并据此判定 Success。
- PackerEngine.WriteLauncher 改为返回 bool（复制失败/模板缺失写 Warnings 与 Error 并返回 false）；
  Run 的 res.Success 额外要求 launcherOk（未勾选生成启动器时不强制）。

用法：python 一键修复.py
幂等：已修复的文件跳过修改直接自检。自检只用临时目录编译测试程序与模拟解包工具，不碰 dist/ 和真实解包器。
"""

import os
import subprocess
import sys
import tempfile

BASE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(BASE, "src")

UNPACKER_REPL = [
    (
        '''            CountFiles(outDir, r);
            r.Success = r.FileCount > 0;
            if (res.ExitCode != 0 && !r.Success)
            {''',
        '''            CountFiles(outDir, r);
            // 必须以进程退出码为准：非零退出说明只解出了部分文件，不能当成完整成功
            r.Success = res.ExitCode == 0 && r.FileCount > 0;
            if (res.ExitCode != 0)
            {''',
    ),
    (
        '''            CountFiles(outDir, r);
            r.Success = r.FileCount > 0;
            return r;
        }

        // ───────── MSI 管理安装 ─────────''',
        '''            CountFiles(outDir, r);
            r.Success = res.ExitCode == 0 && r.FileCount > 0;
            if (res.ExitCode != 0)
                r.Log += "\\n7-Zip 退出码 " + res.ExitCode + "：解包不完整（存在错误或损坏数据），不按成功处理。";
            return r;
        }

        // ───────── MSI 管理安装 ─────────''',
    ),
    (
        '''            r.Log = "退出码 " + res.ExitCode + "\\n" + res.StdErr;

            // 管理安装最常见的失败原因是当前进程没有管理员提升（1603/1925）。
            // 用 runas 重试一次：会弹 UAC，用户点"是"后以管理员静默安装。
            if (res.ExitCode != 0)
            {
                r.Log += "\\n尝试以管理员权限重试（请在弹出的 UAC 提示中点\\"是\\"）…";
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
                            r.Log += "\\n提升后退出码 " + p.ExitCode;
                        else
                            r.Log += "\\n提升后超时或被取消。";
                    }
                }
                catch (Exception ex)
                {
                    r.Log += "\\n提升重试失败：" + ex.Message;
                }
            }

            DeleteQuiet(Path.Combine(outDir, "_msi.log"));
            CountFiles(outDir, r);
            r.Success = r.FileCount > 0;''',
        '''            r.Log = "退出码 " + res.ExitCode + "\\n" + res.StdErr;
            int exitCode = res.ExitCode;

            // 管理安装最常见的失败原因是当前进程没有管理员提升（1603/1925）。
            // 用 runas 重试一次：会弹 UAC，用户点"是"后以管理员静默安装。
            if (res.ExitCode != 0)
            {
                r.Log += "\\n尝试以管理员权限重试（请在弹出的 UAC 提示中点\\"是\\"）…";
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
                            r.Log += "\\n提升后退出码 " + exitCode;
                        }
                        else
                        {
                            exitCode = -1;
                            r.Log += "\\n提升后超时或被取消。";
                        }
                    }
                }
                catch (Exception ex)
                {
                    exitCode = -2;
                    r.Log += "\\n提升重试失败：" + ex.Message;
                }
            }

            DeleteQuiet(Path.Combine(outDir, "_msi.log"));
            CountFiles(outDir, r);
            r.Success = exitCode == 0 && r.FileCount > 0;
            if (!r.Success && exitCode != 0)
                r.Log += "\\n管理安装最终退出码 " + exitCode + "，解压不完整。";''',
    ),
    (
        '''            var res = Proc.Run(exe, "x -y -o\\"" + outDir + "\\" \\"" + installer + "\\"", 180000);
            r.Log = res.StdOut + res.StdErr;
            CountFiles(outDir, r);
            r.Success = r.FileCount > 0;
            return r;''',
        '''            var res = Proc.Run(exe, "x -y -o\\"" + outDir + "\\" \\"" + installer + "\\"", 180000);
            r.Log = res.StdOut + res.StdErr;
            CountFiles(outDir, r);
            r.Success = res.ExitCode == 0 && r.FileCount > 0;
            if (res.ExitCode != 0)
                r.Log += "\\n7za 退出码 " + res.ExitCode + "：直接展开不完整，不按成功处理。";
            return r;''',
    ),
]

ENGINE_REPL = [
    (
        '''                // ── 5. 生成启动器
                if (opt.GenerateLauncher)
                {
                    log("[5/7] 生成启动器…");
                    WriteLauncher(outRoot, appName, mainExe, opt, log, res);
                }''',
        '''                // ── 5. 生成启动器
                bool launcherOk = !opt.GenerateLauncher;
                if (opt.GenerateLauncher)
                {
                    log("[5/7] 生成启动器…");
                    launcherOk = WriteLauncher(outRoot, appName, mainExe, opt, log, res);
                }''',
    ),
    (
        '''                res.Success = !string.IsNullOrEmpty(mainExe) || !opt.DoUnpack;
                if (!res.Success) res.Error = "未能定位主程序，输出不完整。";''',
        '''                // 只要要求生成启动器，启动器复制成功就是打包成功的前提（避免缺入口 EXE 却报完成）
                res.Success = (!string.IsNullOrEmpty(mainExe) || !opt.DoUnpack) && launcherOk;
                if (!res.Success && string.IsNullOrEmpty(res.Error))
                    res.Error = launcherOk ? "未能定位主程序，输出不完整。"
                                          : "启动器生成失败，便携目录缺少入口 EXE。";''',
    ),
    (
        '''        void WriteLauncher(string outRoot, string appName, string mainExe,
                           PackOptions opt, Action<string> log, PackResult res)''',
        '''        bool WriteLauncher(string outRoot, string appName, string mainExe,
                           PackOptions opt, Action<string> log, PackResult res)''',
    ),
    (
        '''            if (File.Exists(_launcherTemplate))
            {
                string dest = Path.Combine(outRoot, appName + ".exe");
                try
                {
                    File.Copy(_launcherTemplate, dest, true);
                    res.GeneratedFiles.Add(dest);
                    log("    启动器：" + Path.GetFileName(dest));
                }
                catch (Exception ex) { log("    复制启动器失败：" + ex.Message); }
            }
            else
            {
                log("    ⚠ 缺少启动器模板，只生成了配置。");
                res.Warnings.Add("启动器模板缺失，便携目录里没有入口 exe。");
            }
        }''',
        '''            if (File.Exists(_launcherTemplate))
            {
                string dest = Path.Combine(outRoot, appName + ".exe");
                try
                {
                    File.Copy(_launcherTemplate, dest, true);
                    res.GeneratedFiles.Add(dest);
                    log("    启动器：" + Path.GetFileName(dest));
                    return true;
                }
                catch (Exception ex)
                {
                    log("    复制启动器失败：" + ex.Message);
                    res.Warnings.Add("复制启动器失败：" + ex.Message);
                    res.Error = "复制启动器失败：" + ex.Message;
                    return false;
                }
            }
            else
            {
                log("    ⚠ 缺少启动器模板，只生成了配置。");
                res.Warnings.Add("启动器模板缺失，便携目录里没有入口 exe。");
                res.Error = "启动器模板缺失，便携目录里没有入口 exe。";
                return false;
            }
        }''',
    ),
]


def _patch(path, repls, markers):
    raw = open(path, "rb").read()
    crlf = b"\r\n" in raw
    bom = raw.startswith(b"\xef\xbb\xbf")
    text = raw.decode("utf-8-sig" if bom else "utf-8").replace("\r\n", "\n")
    for old, new in repls:
        if new in text:
            continue
        if text.count(old) != 1:
            raise RuntimeError("%s 片段匹配数不是 1（实际 %d）：\n%s"
                               % (os.path.basename(path), text.count(old), old[:90]))
        text = text.replace(old, new)
    if not all(m in text for m in markers):
        raise RuntimeError("%s 修补后缺少标记" % path)
    out = text.replace("\n", "\r\n") if crlf else text
    data = (b"\xef\xbb\xbf" if bom else b"") + out.encode("utf-8")
    if data != raw:
        with open(path, "wb") as f:
            f.write(data)
        print("[已修补] %s" % os.path.basename(path))
    else:
        print("[跳过] %s 已包含修复" % os.path.basename(path))


def apply_patches():
    _patch(os.path.join(SRC, "Packer", "Unpacker.cs"), UNPACKER_REPL,
           ["r.Success = res.ExitCode == 0 && r.FileCount > 0;", "int exitCode = res.ExitCode;"])
    _patch(os.path.join(SRC, "Packer", "PackerEngine.cs"), ENGINE_REPL,
           ["bool launcherOk", "res.Success = (!string.IsNullOrEmpty(mainExe) || !opt.DoUnpack) && launcherOk;"])


def _find_csc():
    windir = os.environ.get("WINDIR", r"C:\Windows")
    for rel in (r"Microsoft.NET\Framework64\v4.0.30319\csc.exe",
                r"Microsoft.NET\Framework\v4.0.30319\csc.exe"):
        p = os.path.join(windir, rel)
        if os.path.isfile(p):
            return p
    raise RuntimeError("找不到系统 csc.exe")


FAKE_TOOL_CS = r"""using System;
using System.IO;

class FakeTool
{
    static int Main(string[] args)
    {
        string outDir = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("-o") && a.Length > 2) outDir = a.Substring(2).Trim('"');
            else if (a == "-d" && i + 1 < args.Length) outDir = args[i + 1].Trim('"');
        }
        if (string.IsNullOrEmpty(outDir)) return 9;
        Directory.CreateDirectory(outDir);
        string exeName = Path.GetFileNameWithoutExtension(System.Reflection.Assembly.GetExecutingAssembly().Location);
        string modeFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, exeName + ".mode.txt");
        string mode = File.Exists(modeFile) ? File.ReadAllText(modeFile).Trim() : "ok";
        if (mode == "partial_fail")
        {
            File.WriteAllBytes(Path.Combine(outDir, "main.exe"), new byte[] { 77, 90, 1 });
            File.WriteAllBytes(Path.Combine(outDir, "partial_marker.dll"), new byte[] { 1, 2, 3 });
            Console.Error.WriteLine("CRC error while extracting helper.dll");
            return 2;
        }
        File.WriteAllBytes(Path.Combine(outDir, "main.exe"), new byte[] { 77, 90, 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(outDir, "helper.dll"), new byte[] { 5, 6, 7, 8 });
        return 0;
    }
}
"""

HARNESS_CS = r"""using System;
using System.IO;
using System.Reflection;
using PortableKit.Packer;

class Harness
{
    static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
    }

    static void CopyFake(string fakeExe, string dir, string name, string mode)
    {
        Directory.CreateDirectory(dir);
        File.Copy(fakeExe, Path.Combine(dir, name), true);
        File.WriteAllText(Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + ".mode.txt"), mode);
    }

    static PortableKit.Unpacker_Placeholder _unused;

    static int Main()
    {
        try
        {
            string root = Path.Combine(Path.GetTempPath(), "pk_fix_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string fakeExe = Path.Combine(root, "FakeTool.exe");
            // fake tool exe is copied next to this harness by Python
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FakeTool.exe"), fakeExe);

            string installer = Path.Combine(root, "setup.exe");
            File.WriteAllBytes(installer, new byte[] { 77, 90, 0, 0, 0, 0, 0, 0 });

            // ── 39 ──
            string tool1 = Path.Combine(root, "tools1");
            CopyFake(fakeExe, tool1, "7za.exe", "partial_fail");
            CopyFake(fakeExe, tool1, "innoextract.exe", "ok");
            string out1 = Path.Combine(root, "out1");
            var u1 = new Unpacker(tool1);
            var ur1 = u1.Unpack(installer, out1, "NSIS");
            Check(ur1.Success, "fallback to inno should succeed");
            Check(ur1.Method.Contains("Inno"), "expected Inno method after failed 7z, got: " + ur1.Method);
            Check(!File.Exists(Path.Combine(out1, "partial_marker.dll")), "partial 7z output not cleaned before fallback");

            string tool2 = Path.Combine(root, "tools2");
            CopyFake(fakeExe, tool2, "7za.exe", "partial_fail");
            CopyFake(fakeExe, tool2, "innoextract.exe", "partial_fail");
            string out2 = Path.Combine(root, "out2");
            var ur2 = new Unpacker(tool2).Unpack(installer, out2, "NSIS");
            Check(!ur2.Success, "Unpack should fail when all external tools exit non-zero");
            Check(Directory.GetFiles(out2, "*", SearchOption.AllDirectories).Length == 0, "failed output dir should be cleaned");

            // Direct per-method checks: FileCount > 0 but Success must be false on exit != 0
            string out3 = Path.Combine(root, "out3"); Directory.CreateDirectory(out3);
            var u7 = new Unpacker(tool2);
            var m7 = typeof(Unpacker).GetMethod("Unpack7z", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(string), typeof(string) }, null);
            var r7 = (Unpacker.Result)m7.Invoke(u7, new object[] { installer, out3 });
            Check(!r7.Success && r7.FileCount > 0, "7z partial files with exit 2 must not be Success");

            string out4 = Path.Combine(root, "out4"); Directory.CreateDirectory(out4);
            var mi = typeof(Unpacker).GetMethod("UnpackMsiExtract", BindingFlags.Instance | BindingFlags.NonPublic);
            var rm = (Unpacker.Result)mi.Invoke(u7, new object[] { installer, out4 });
            Check(!rm.Success && rm.FileCount > 0, "msi-extract partial files with exit 2 must not be Success");

            string out5 = Path.Combine(root, "out5"); Directory.CreateDirectory(out5);
            var min = typeof(Unpacker).GetMethod("UnpackInno", BindingFlags.Instance | BindingFlags.NonPublic);
            var rin = (Unpacker.Result)min.Invoke(new Unpacker(tool2), new object[] { installer, out5 });
            Check(!rin.Success && rin.FileCount > 0, "inno partial files with exit 2 must not be Success");
            Console.WriteLine("[自检通过] 39 外部解包非零退出码即使留下文件也判失败并清理/降级到下一解包方式");

            // ── 40 ──
            string toolOk = Path.Combine(root, "tools_ok");
            CopyFake(fakeExe, toolOk, "7za.exe", "ok");

            string tpl = Path.Combine(root, "PortableLauncher.exe");
            File.WriteAllBytes(tpl, new byte[] { 77, 90, 9, 9, 9 });

            // Case A: mainExe 找到（DoUnpack=true 由假 7za 正常解出 main.exe）+ 模板被占用锁定
            using (var lockStream = new FileStream(tpl, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var eng = new PackerEngine(toolOk, tpl);
                var resA = eng.Run(new PackOptions { InstallerPath = installer, OutputRoot = root, AppName = "AppA", DoUnpack = true, GenerateLauncher = true });
                Check(!string.IsNullOrEmpty(resA.MainExe) && File.Exists(resA.MainExe), "control: mainExe should have been found");
                Check(!resA.Success, "launcher copy failure must make Run.Success false even when mainExe found");
                Check(resA.Error.Contains("复制启动器失败"), "expected copy error in res.Error, got: " + resA.Error);
                Check(!File.Exists(Path.Combine(resA.OutputDir, "AppA.exe")), "missing launcher exe must not exist");
                Check(resA.Warnings.Count > 0, "expected warning for launcher copy failure");
            }
            Console.WriteLine("[自检通过] 40 主程序已找到但启动器复制被占用失败时 Run.Success=false 且带明确错误原因");

            // Case B: 模板存在但已被锁（通过 File.Exists 检查）+ DoUnpack=false，失败同样不判成功
            using (var lockStream2 = new FileStream(tpl, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var resB = new PackerEngine(toolOk, tpl).Run(new PackOptions { InstallerPath = installer, OutputRoot = root, AppName = "AppB", DoUnpack = false, GenerateLauncher = true });
                Check(!resB.Success, "DoUnpack=false + failed launcher copy should not be Success");
            }

            // 对照：模板正常可复制时成功
            var resOk = new PackerEngine(toolOk, tpl).Run(new PackOptions { InstallerPath = installer, OutputRoot = root, AppName = "AppOk", DoUnpack = false, GenerateLauncher = true });
            Check(resOk.Success && File.Exists(Path.Combine(resOk.OutputDir, "AppOk.exe")), "unlocked template control should succeed");

            // 对照：模板缺失但要求生成启动器时判失败；不勾选生成启动器时不受模板缺失影响
            string missingTpl = Path.Combine(root, "no_such_tpl.exe");
            var resMiss = new PackerEngine(toolOk, missingTpl).Run(new PackOptions { InstallerPath = installer, OutputRoot = root, AppName = "AppMiss", DoUnpack = false, GenerateLauncher = true });
            Check(!resMiss.Success, "missing template with GenerateLauncher=true should fail");
            var resSkip = new PackerEngine(toolOk, missingTpl).Run(new PackOptions { InstallerPath = installer, OutputRoot = root, AppName = "AppSkip", DoUnpack = false, GenerateLauncher = false });
            Check(resSkip.Success, "GenerateLauncher=false should not require launcher");
            Console.WriteLine("[自检通过] 40 对照场景（正常复制成功、模板缺失失败、主动跳过生成不强制）全部符合预期");

            try { Directory.Delete(root, true); } catch { }
            Console.WriteLine("SELFTEST_OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("SELFTEST_FAIL: " + ex);
            return 2;
        }
    }
}
"""
# 去掉无用占位行，避免类型不存在报错
HARNESS_CS = HARNESS_CS.replace("    static PortableKit.Unpacker_Placeholder _unused;\n\n", "")


def selftest():
    csc = _find_csc()
    with tempfile.TemporaryDirectory(prefix="pk_selftest_") as td:
        fake_cs = os.path.join(td, "FakeTool.cs")
        with open(fake_cs, "wb") as f:
            f.write(b"\xef\xbb\xbf" + FAKE_TOOL_CS.encode("utf-8"))
        fake_exe = os.path.join(td, "FakeTool.exe")
        r0 = subprocess.run(
            [csc, "/nologo", "/target:exe", "/out:" + fake_exe, fake_cs],
            capture_output=True, timeout=120)
        if r0.returncode != 0:
            raise RuntimeError("FakeTool 编译失败：\n" + r0.stdout.decode("utf-8", "replace"))

        hp = os.path.join(td, "Harness.cs")
        with open(hp, "wb") as f:
            f.write(b"\xef\xbb\xbf" + HARNESS_CS.encode("utf-8"))
        exe = os.path.join(td, "Harness.exe")
        rel = lambda *p: os.path.join(SRC, *p)
        sources = [
            rel("Common", "Native.cs"), rel("Common", "Proc.cs"),
            rel("Analyzer", "PeInfo.cs"), rel("Analyzer", "Signal.cs"),
            rel("Analyzer", "SignalRules.cs"), rel("Analyzer", "Analyzer.cs"),
            rel("Analyzer", "Report.cs"), rel("Launcher", "LauncherConfig.cs"),
            rel("Packer", "Unpacker.cs"), rel("Packer", "RegGenerator.cs"),
            rel("Packer", "PackerEngine.cs"),
        ]
        cmd = [csc, "/nologo", "/target:exe", "/platform:anycpu", "/codepage:65001",
               "/out:" + exe,
               "/reference:System.dll", "/reference:System.Core.dll",
               "/reference:System.Drawing.dll", "/reference:System.Windows.Forms.dll"] + sources + [hp]
        r1 = subprocess.run(cmd, capture_output=True, timeout=180)
        if r1.returncode != 0:
            raise RuntimeError("自检程序编译失败：\n" + (r1.stdout.decode("utf-8", "replace") + r1.stderr.decode("utf-8", "replace")))
        r2 = subprocess.run([exe], capture_output=True, timeout=180)
        out = r2.stdout.decode("utf-8", "replace")
        err = r2.stderr.decode("utf-8", "replace")
        if r2.returncode != 0 or "SELFTEST_OK" not in out:
            raise RuntimeError("自检执行失败：\n%s\n%s" % (out, err))
        for line in out.splitlines():
            if line.startswith("[自检通过]"):
                print(line)


def main():
    apply_patches()
    selftest()
    print("\n全部修复与隔离自检已完成（测试程序与模拟工具均位于临时目录并已自动清理）。")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as e:  # noqa: BLE001
        print("\n修复或自检失败: %s" % e)
        sys.exit(1)
