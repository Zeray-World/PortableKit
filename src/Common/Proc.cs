using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace PortableKit.Common
{
    /// <summary>
    /// 子进程执行封装。所有外部工具（7za / innoextract / msiexec）统一走这里，
    /// 避免各处重复拼命令行、重复处理编码。
    /// </summary>
    public static class Proc
    {
        public class Result
        {
            public int ExitCode;
            public string StdOut = "";
            public string StdErr = "";
            public bool TimedOut;
            public override string ToString()
            {
                return "exit=" + ExitCode + (TimedOut ? " (timeout)" : "") +
                       (StdErr.Length > 0 ? "\nstderr: " + StdErr.Trim() : "");
            }
        }

        public static Result Run(string exe, string args, int timeoutMs, string workDir = null)
        {
            var r = new Result();
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (!string.IsNullOrEmpty(workDir)) psi.WorkingDirectory = workDir;

            var sbOut = new StringBuilder();
            var sbErr = new StringBuilder();
            try
            {
                using (var p = new Process())
                {
                    p.StartInfo = psi;
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) sbOut.AppendLine(e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) sbErr.AppendLine(e.Data); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        r.TimedOut = true;
                        r.ExitCode = -1;
                    }
                    else
                    {
                        p.WaitForExit(); // flush async readers
                        r.ExitCode = p.ExitCode;
                    }
                }
            }
            catch (Exception ex)
            {
                r.ExitCode = -2;
                sbErr.AppendLine("启动失败: " + ex.Message);
            }
            r.StdOut = sbOut.ToString();
            r.StdErr = sbErr.ToString();
            return r;
        }
    }
}
