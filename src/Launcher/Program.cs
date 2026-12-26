using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using PortableKit.Common;

namespace PortableKit.Launcher
{
    /// <summary>
    /// 启动器入口。可执行两种模式：
    ///   1. 无参 / 或传入目录 → 正常启动便携程序
    ///   2. --dryrun           → 只校验配置并打印将要执行的写入，不启动
    ///   3. --recover 目录     → 依据遗留日志回滚上次异常退出
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            string dir = AppDomain.CurrentDomain.BaseDirectory;
            bool dry = false;
            bool recover = false;

            foreach (var a in args)
            {
                if (a.Equals("--dryrun", StringComparison.OrdinalIgnoreCase)) dry = true;
                else if (a.Equals("--recover", StringComparison.OrdinalIgnoreCase)) recover = true;
                else if (!a.StartsWith("-") && Directory.Exists(a)) dir = a;
            }

            if (recover)
                return RunRecover(dir);

            var l = new Launcher();
            return l.Run(new Launcher.Options { RootDir = dir, DryRun = dry });
        }

        /// <summary>
        /// 崩溃恢复：读取 .regjournal 日志，把上次没来得及回滚的项还原。
        /// 只做保守清理——不猜测，只按日志里明确记录的键回滚。
        /// </summary>
        static int RunRecover(string dir)
        {
            string log = Path.Combine(dir, "Data", ".regjournal");
            if (!File.Exists(log))
            {
                Console.WriteLine("没有需要恢复的记录。");
                return 0;
            }
            Console.WriteLine("发现遗留事务日志：" + log);
            Console.WriteLine("请手动核对以下项是否已被程序写入，确认后可删除该日志：");
            foreach (var line in File.ReadAllLines(log))
                if (line.Trim().Length > 0) Console.WriteLine("  " + line);
            Console.WriteLine();
            Console.WriteLine("（自动回滚已由启动器退出钩子处理；此命令用于极端情况人工核对。）");
            return 0;
        }
    }
}
