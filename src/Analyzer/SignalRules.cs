using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using PortableKit.Common;

namespace PortableKit.Analyzer
{
    /// <summary>
    /// 结构特征识别引擎。
    ///
    /// 【设计铁律】禁止出现任何具体软件名/厂商名的判断分支。
    /// 所有规则都必须能回答："如果换个同类型的软件，这条规则是否依然成立？" 成立才允许写入。
    /// 因此这里识别的是：内核回调、驱动加载、服务注册、资源管理器扩展、文件系统过滤、
    /// 网络栈挂钩、计划任务、开机自启、特权 API 等——这些是"为什么它不能便携"的根因。
    /// </summary>
    public static class SignalRules
    {
        // ───────────────────────── 内核级 / 驱动级 特征 ─────────────────────────

        /// <summary>只在驱动/内核组件里才出现的导入函数。出现即说明带内核态组件。</summary>
        static readonly string[] KERNEL_IMPORTS = new string[]
        {
            "IoCreateDevice", "IoCreateSymbolicLink", "IoRegisterDeviceExtension",
            "PsSetCreateProcessNotifyRoutine", "PsSetCreateThreadNotifyRoutine",
            "PsSetLoadImageNotifyRoutine", "ObRegisterCallbacks",
            "CmRegisterCallback", "CmRegisterCallbackEx",
            "FltRegisterFilter", "FltStartFiltering",
            "ZwLoadDriver", "KeBugCheck", "Mmx", "MmProbeAndLockPages"
        };

        /// <summary>用户态驱动加载 / 内核交互 API。</summary>
        static readonly string[] DRIVER_LOAD_IMPORTS = new string[]
        {
            "NtLoadDriver", "RtlMoveMemory_Load", "ZwLoadDriver",
            "CreateServiceW", "StartServiceW", "EnumServicesStatusExW",
            "OpenSCManagerW", "ChangeServiceConfig2W"
        };

        /// <summary>进程/线程/模块级别的侵入式 API，杀软、反作弊、监控类重度使用。</summary>
        static readonly string[] INTRUSION_IMPORTS = new string[]
        {
            "OpenProcess", "CreateRemoteThread", "WriteProcessMemory",
            "ReadProcessMemory", "SetWindowsHookExW", "SetWindowsHookExA",
            "NtQuerySystemInformation", "DeviceIoControl", "NtSetSystemInformation",
            "AdjustTokenPrivileges", "LookupPrivilegeValueW",
            "DebugActiveProcess", "PsSetCreateProcessNotifyRoutineEx"
        };

        /// <summary>外壳扩展 / 资源管理器内建扩展，这类东西没注册表就没功能。</summary>
        static readonly string[] SHELL_EXTENSION_IMPORTS = new string[]
        {
            "SHChangeNotifyRegister", "IShellExtInit", "IContextMenu",
            "DllRegisterServer", "DllInstall", "DllGetClassObject"
        };

        /// <summary>防火墙 / 网络栈挂钩特征。</summary>
        static readonly string[] NETWORK_HOOK_IMPORTS = new string[]
        {
            "WFP", "FwpmEngineOpen0", "FwpmFilterAdd0", "FwpmCalloutRegister0",
            "SetSockOpt_NET", "WSAIoctl", "Mswsock", "TransmitFile"
        };

        // ───────────────────────── 路径 / 字符串特征 ─────────────────────────

        /// <summary>系统级可写目录。写到这些地方就不可能便携。</summary>
        static readonly string[] SYSTEM_WRITE_PATHS = new string[]
        {
            "\\Windows\\System32\\drivers\\", "\\Windows\\System32\\config\\",
            "\\ProgramData\\", "\\Windows\\Temp\\", "\\Windows\\System32\\"
        };

        /// <summary>文件系统过滤 / 驱动服务注册的典型字符串。</summary>
        static readonly string[] DRIVER_STRING_PATTERNS = new string[]
        {
            "\\SystemRoot\\System32\\drivers\\", "\\\\.\\", "ImagePath",
            "FileSystem\\", "\\Registry\\Machine\\System\\CurrentControlSet\\Services\\"
        };

        static readonly string[] SERVICE_STRING_PATTERNS = new string[]
        {
            "CurrentControlSet\\Services", "SYSTEM\\CurrentControlSet", "StartService",
            "sc create", "服务", "SERVICE_WIN32_OWN_PROCESS", "SERVICE_AUTO_START"
        };

        static readonly string[] SCHEDULED_TASK_PATTERNS = new string[]
        {
            "Schedule.Service", "schtasks", "ITaskService", "\\Tasks\\", "Task Scheduler"
        };

        static readonly string[] AUTORUN_PATTERNS = new string[]
        {
            "CurrentVersion\\Run", "CurrentVersion\\RunOnce", "Winlogon", "AppInit_DLLs",
            "Shell\\Open\\Command", "StartupApproved"
        };

        static readonly string[] BHO_PATTERNS = new string[]
        {
            "\\Explorer\\Browser Helper Objects", "ShellIconOverlayIdentifiers",
            "Shell\\ContextMenuHandlers", "Shell\\ExtShellFolderViews",
            "\\ShellServiceObjectDelayLoad", "\\ShellExecuteHooks"
        };

        static readonly string[] FONT_INSTALL_PATTERNS = new string[]
        {
            "AddFontResource", "\\Fonts\\", "RemoveFontResource"
        };

        static readonly string[] LICENSE_PATTERNS = new string[]
        {
            "HARDWARE\\", "MachineGuid", "VolumeSerialNumber", "Win32_ComputerSystemProduct",
            "Win32_BaseBoard", "Win32_BIOS", "ProductId", "SQMClient"
        };

        // ════════════════════ 主入口 ════════════════════

        public static List<Signal> EvaluateInstaller(PeInfo pe, string filePath)
        {
            var list = new List<Signal>();
            if (pe == null || !pe.IsValid) return list;

            // 1. 安装器自身带内核组件？极少见但存在（驱动安装包）
            CheckKernel(pe, list, "安装包本体");

            // 2. 安装包自身是否请求管理员权限
            if (pe.RequireAdmin)
                list.Add(new Signal("inst_admin", "安装包要求管理员权限", Severity.Info, 0, "权限",
                    "安装包 manifest 声明 requireAdministrator，安装过程会写系统区域。",
                    "这是安装器的正常行为，不影响最终便携版。")
                    .AddEvidence("requestedExecutionLevel = requireAdministrator"));

            // 3. 安装包里内嵌的驱动文件（从字符串看 .sys 引用）
            var sysRefs = pe.FindStrings(".sys", "\\drivers\\");
            if (sysRefs.Count >= 3)
                list.Add(new Signal("inst_driver_payload", "安装包内含内核驱动文件", Severity.Severe, -25, "内核",
                    "安装包字符串中多次出现 .sys 驱动路径，安装后会注册内核驱动。",
                    "驱动必须装进系统目录并注册服务，无法随目录携带。这类软件做不成真正便携版。")
                    .AddEvidence(sysRefs.Count + " 处驱动路径引用"));

            return list;
        }

        public static List<Signal> EvaluateMainExe(PeInfo pe, string filePath)
        {
            var list = new List<Signal>();
            if (pe == null || !pe.IsValid) return list;

            CheckKernel(pe, list, "主程序");
            CheckPrivilege(pe, list);
            CheckShellExtension(pe, list);
            CheckAutostart(pe, list);
            CheckScheduledTask(pe, list);
            CheckNetworkHook(pe, list);
            CheckLicenseBinding(pe, list);
            CheckFont(pe, list);
            CheckArchitecture(pe, list);
            CheckPortabilityEvidence(pe, list);

            // 正面信号
            if (pe.IsDotNet)
                list.Add(new Signal("pos_dotnet", ".NET 程序", Severity.Info, +3, "其他",
                    "主程序是 .NET 程序，依赖框架但通常不写系统区域。", "有利于便携化。"));
            if (pe.ImportsDll("version.dll") && !pe.ImportsDll("advapi32"))
                list.Add(new Signal("pos_simple", "依赖面很小", Severity.Info, +2, "其他",
                    "导入表很小，几乎不碰系统级 API。", "有利于便携化。"));

            return list;
        }

        // ════════════════════ 各检查项 ════════════════════

        static void CheckKernel(PeInfo pe, List<Signal> list, string scope)
        {
            var hitKernel = new List<string>();
            foreach (var f in KERNEL_IMPORTS)
                if (pe.ImportsAny(f)) hitKernel.Add(f);

            if (hitKernel.Count >= 2)
            {
                var s = new Signal("kernel_component", scope + "包含内核态组件", Severity.Blocker, -60, "内核",
                    "导入表出现多个仅内核驱动才使用的函数，说明该文件是驱动或内含驱动加载逻辑。",
                    "内核驱动必须安装到系统目录并注册服务，随目录拷走无法工作。这是结构性障碍，无法通过设置规避。");
                foreach (var h in hitKernel) s.AddEvidence("导入 " + h);
                list.Add(s);
            }
            else if (hitKernel.Count == 1)
            {
                list.Add(new Signal("kernel_suspect", scope + "出现内核相关导入", Severity.Moderate, -12, "内核",
                    "发现 1 个内核态函数导入，可能只是探测而非实际使用。",
                    "打包后需实机验证；若功能异常，说明确实依赖内核组件。")
                    .AddEvidence("导入 " + hitKernel[0]));
            }

            // 驱动加载服务
            var drvHits = new List<string>();
            foreach (var f in new[] { "NtLoadDriver", "ZwLoadDriver" })
                if (pe.ImportsAny(f)) drvHits.Add(f);
            if (drvHits.Count > 0)
            {
                var s = new Signal("driver_load", scope + "具备加载驱动能力", Severity.Severe, -30, "内核",
                    "导入了运行时加载驱动的 API，运行时会向系统注册内核驱动。",
                    "驱动装载需要管理员权限且写系统区域，便携版无法携带。");
                foreach (var h in drvHits) s.AddEvidence("导入 " + h);
                list.Add(s);
            }
        }

        static void CheckPrivilege(PeInfo pe, List<Signal> list)
        {
            bool priv = pe.ImportsAny("AdjustTokenPrivileges") && pe.ImportsAny("LookupPrivilegeValueW");
            if (priv)
            {
                list.Add(new Signal("priv_escalation", "运行期需要提升权限", Severity.Moderate, -15, "权限",
                    "程序会主动调整自身令牌权限，通常用于获取调试/备份/加载驱动等特权。",
                    "便携版在普通用户下可能功能受限，需要以管理员身份运行。")
                    .AddEvidence("AdjustTokenPrivileges + LookupPrivilegeValueW"));
            }
        }

        static void CheckShellExtension(PeInfo pe, List<Signal> list)
        {
            // 有 DllRegisterServer 导出的 DLL 才是外壳扩展
            bool regServer = false;
            foreach (var e in pe.Exports)
                if (string.Equals(e, "DllRegisterServer", StringComparison.OrdinalIgnoreCase)) regServer = true;

            if (!regServer) return;

            var hits = new List<string>();
            foreach (var f in SHELL_EXTENSION_IMPORTS)
                if (pe.ImportsAny(f)) hits.Add(f);

            if (hits.Count > 0 || pe.Exports.Count > 0)
            {
                var s = new Signal("shell_extension", "包含外壳扩展组件", Severity.Severe, -28, "注册表",
                    "该文件导出 DllRegisterServer，属于需要注册进资源管理器的扩展（右键菜单/图标叠加/预览等）。",
                    "外壳扩展必须写入注册表并重启资源管理器才生效，可以靠 .reg 补丁解决，但会污染宿主系统。");
                s.AddEvidence("导出 DllRegisterServer");
                foreach (var h in hits) s.AddEvidence("导入 " + h);
                list.Add(s);
            }
        }

        static void CheckAutostart(PeInfo pe, List<Signal> list)
        {
            var hits = pe.FindStrings(AUTORUN_PATTERNS);
            if (hits.Count == 0) return;

            var s = new Signal("autostart", "会写开机自启项", Severity.Moderate, -12, "注册表",
                "字符串中包含开机自启注册表路径，安装或首次运行时会登记自启动。",
                "可在.reg 补丁中保留，或打包时剔除；不影响便携性，但会在宿主留下痕迹。");
            foreach (var h in hits) s.AddEvidence(Trunc(h, 90));
            list.Add(s);
        }

        static void CheckScheduledTask(PeInfo pe, List<Signal> list)
        {
            var hits = pe.FindStrings(SCHEDULED_TASK_PATTERNS);
            if (hits.Count < 2) return;
            var s = new Signal("scheduled_task", "依赖计划任务", Severity.Moderate, -14, "系统集成",
                "字符串中出现计划任务调度接口，安装后会注册计划任务。",
                "计划任务属于系统级对象，便携版需要在宿主注册；建议打包时保留为可选步骤。");
            foreach (var h in hits) s.AddEvidence(Trunc(h, 90));
            list.Add(s);
        }

        static void CheckNetworkHook(PeInfo pe, List<Signal> list)
        {
            var hits = new List<string>();
            foreach (var f in new[] { "FwpmEngineOpen0", "FwpmFilterAdd0", "FwpmCalloutRegister0" })
                if (pe.ImportsAny(f)) hits.Add(f);
            if (hits.Count == 0) return;

            var s = new Signal("network_filter", "会注册网络过滤驱动", Severity.Blocker, -45, "内核",
                "导入了 Windows 过滤平台（WFP）注册接口，运行时会向系统注入网络过滤层。",
                "网络过滤属于内核级系统集成，必须安装驱动，无法便携化。");
            foreach (var h in hits) s.AddEvidence("导入 " + h);
            list.Add(s);
        }

        static void CheckLicenseBinding(PeInfo pe, List<Signal> list)
        {
            var hits = pe.FindStrings(LICENSE_PATTERNS);
            if (hits.Count < 3) return;
            var s = new Signal("machine_binding", "疑似机器码绑定", Severity.Minor, -6, "授权",
                "读取了主板/BIOS/机器唯一标识等硬件信息，可能用于授权绑定或设备指纹。",
                "换机器后可能需要重新授权；便携版本身不受影响。");
            foreach (var h in hits) s.AddEvidence(Trunc(h, 80));
            list.Add(s);
        }

        static void CheckFont(PeInfo pe, List<Signal> list)
        {
            if (!pe.ImportsAny("AddFontResource")) return;
            list.Add(new Signal("font_install", "会安装字体到系统", Severity.Minor, -8, "系统集成",
                "导入 AddFontResource，运行时会向系统字体目录注册字体。",
                "字体安装是系统级操作，便携版需改为私有字体加载或放弃该功能。")
                .AddEvidence("导入 AddFontResource"));
        }

        static void CheckArchitecture(PeInfo pe, List<Signal> list)
        {
            if (pe.Is64Bit && !Native.IsCurrentProcess64Bit())
                list.Add(new Signal("arch_mismatch", "目标为 64 位程序", Severity.Info, 0, "架构",
                    "主程序是 64 位，打包工具本身是 32 位。", "不影响便携化，仅提示。"));
        }

        /// <summary>
        /// 正面特征评估：这些是"能便携"的证据。
        /// 有证据才敢说行——没有证据只能是"待验证"，这是本工具不作假的关键。
        /// </summary>
        static void CheckPortabilityEvidence(PeInfo pe, List<Signal> list)
        {
            int evidence = 0;
            var notes = new List<string>();

            // 1. 不带管理员清单 → 不需要 UAC → 大概率不写系统区
            if (!pe.RequireAdmin)
            {
                evidence++;
                notes.Add("清单未要求管理员权限");
            }

            // 2. 不导入系统级写操作 API
            bool sysWrite = pe.ImportsAny(
                "CreateServiceW", "StartServiceW", "OpenSCManagerW",
                "RegSetKeyValueW_HKLM", "NtLoadDriver", "FwpmEngineOpen0");
            if (!sysWrite)
            {
                evidence++;
                notes.Add("未导入服务注册/驱动加载类 API");
            }

            // 3. 无外壳扩展导出
            if (!pe.HasExport("DllRegisterServer") && !pe.HasExport("DllInstall"))
            {
                evidence++;
                notes.Add("无 COM/外壳扩展注册入口");
            }

            // 4. 依赖面小（对便携有利）
            int deps = pe.ImportedDlls.Count;
            if (deps > 0 && deps <= 12)
            {
                evidence++;
                notes.Add("依赖库仅 " + deps + " 个");
            }

            // 5. .NET 程序通常不碰系统区
            if (pe.IsDotNet)
            {
                evidence++;
                notes.Add("为 .NET 程序，隔离性较好");
            }

            // 6. 有数字签名（正规分发的软件，行为通常更规矩）—— 只作参考不单独计满
            if (pe.HasSignature)
                notes.Add("带数字签名");

            if (evidence >= 2)
            {
                var s = new Signal("pos_evidence", "具备便携条件", Severity.Info, +8, "其他",
                    "检测到 " + evidence + " 项有利于便携的特征。",
                    "这些是支持便携化的正面证据。");
                foreach (var n in notes) s.AddEvidence(n);
                list.Add(s);
            }
            else if (evidence == 0 && deps > 0)
            {
                // 一条正面证据都没有，不能给满分结论
                list.Add(new Signal("no_evidence", "未发现便携有利证据", Severity.Minor, -5, "其他",
                    "导入表与清单中未观察到支持便携化的特征，结论只能靠实测。",
                    "建议先导出目录试运行，确认后再投入使用。"));
            }
        }

        // ════════════════════ 安装器类型识别 ════════════════════

        /// <summary>
        /// 识别安装器类型。完全基于结构特征与嵌入标识，不依赖文件名。
        /// 返回 (类型, 说明, 置信度)。
        /// </summary>
        public static Tuple<string, string, int> DetectInstallerType(PeInfo pe, string path)
        {
            string ext = Path.GetExtension(path ?? "").ToLowerInvariant();
            if (ext == ".msi")
                return Tuple.Create("MSI", "Windows Installer 数据库，可直接管理安装解包。", 98);
            if (ext == ".msix" || ext == ".appx")
                return Tuple.Create("MSIX/APPX", "现代打包格式，本质是 zip 容器，可直接展开。", 98);

            // ── 第一步：找内嵌归档的签名偏移。
            // 压缩型安装包（7z SFX / NSIS / Inno）的正文是压缩流，
            // 读字符串和导入表都会失效，只能靠归档签名定位。这是最可靠的判据。
            var arch = DetectEmbeddedArchive(path);
            if (arch != null) return arch;

            if (pe == null || !pe.IsValid)
                return Tuple.Create("非 PE 文件", "可能是压缩包或脚本，将尝试通用解包。", 40);

            // ── 第二步：未压缩的安装器，用导入表 + 字符串判断
            var innoStr = pe.FindStrings("Inno Setup", "InnoSetupLdr", "SetupLdr", "Inno Setup Setup Data");
            if (innoStr.Count > 0)
                return Tuple.Create("Inno Setup", "检测到 Inno Setup 装载器标识，可用 innoextract 无损解包。", 95);

            var nsisStr = pe.FindStrings("Nullsoft", "NSIS", "NullsoftInst");
            if (nsisStr.Count > 0)
                return Tuple.Create("NSIS", "检测到 NSIS 安装器标识，可用 7-Zip 解包。", 93);

            var msStr = pe.FindStrings("InstallShield", "InstallShield Script", "ISSetup");
            if (msStr.Count > 0)
                return Tuple.Create("InstallShield", "检测到 InstallShield 标识，解包较复杂，可能需回退到捕获模式。", 80);

            var wixStr = pe.FindStrings("WiX", "Burn", "wixburn");
            if (wixStr.Count > 0)
                return Tuple.Create("WiX Burn", "检测到 WiX Burn 引导程序，内部为 MSI 链。", 82);

            if (pe.ImportsDll("msi.dll") || pe.ImportsAny("MsiInstallProductW", "MsiOpenPackageW"))
                return Tuple.Create("MSI 引导器", "该 exe 通过 MSI API 安装，内部含 msi 数据。", 85);

            if (pe.ImportsAny("SetupIterateCabinetW", "FDICopy"))
                return Tuple.Create("CAB 安装器", "使用 CAB 解压安装。", 70);

            if (pe.ImportsAny("ShellExecuteExW", "ExtractToFile", "SHFileOperationW"))
                return Tuple.Create("自解压包", "具备自解压行为特征。", 60);

            return Tuple.Create("未知安装器", "未能识别具体类型，将依次尝试多种解包策略。", 35);
        }

        /// <summary>
        /// 在文件里搜索内嵌归档的签名，按偏移位置判断容器格式。
        /// 只扫文件头尾各 2MB，避免大文件耗时。
        /// </summary>
        public static Tuple<string, string, int> DetectEmbeddedArchive(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 1024) return null;

                    // 尾部优先：SFX 的归档总在末尾
                    long tailLen = Math.Min(2 * 1024 * 1024, fs.Length);
                    var tail = new byte[tailLen];
                    fs.Position = fs.Length - tailLen;
                    fs.Read(tail, 0, (int)tailLen);

                    var head = new byte[Math.Min(2 * 1024 * 1024, fs.Length)];
                    fs.Position = 0;
                    fs.Read(head, 0, head.Length);

                    // 7z 签名：37 7A BC AF 27 1C
                    long off7z = IndexOf(head, new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C });
                    if (off7z < 0) off7z = IndexOf(tail, new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C });
                    if (off7z >= 0 && off7z > 0x400)
                        return Tuple.Create("7z 自解压包", "文件内含 7z 归档偏移，可直接用 7-Zip 解包。", 96);

                    // RAR 签名
                    if (Contains(head, Encoding.ASCII.GetBytes("Rar!\x1a\x07")) ||
                        Contains(tail, Encoding.ASCII.GetBytes("Rar!\x1a\x07")))
                        return Tuple.Create("RAR 自解压包", "文件内含 RAR 归档，可用 7-Zip 解包。", 90);

                    // ZIP：本地文件头 PK\3\4 或目录尾 PK\5\6
                    if (Contains(tail, Encoding.ASCII.GetBytes("PK\x05\x06")) ||
                        Contains(head, Encoding.ASCII.GetBytes("PK\x03\x04")))
                        return Tuple.Create("ZIP 容器", "文件内含 ZIP 归档，可直接展开。", 92);

                    // CAB：MSCF
                    if (Contains(head, Encoding.ASCII.GetBytes("MSCF")) ||
                        Contains(tail, Encoding.ASCII.GetBytes("MSCF")))
                        return Tuple.Create("CAB 自解压包", "文件内含 CAB 归档。", 85);

                    // NSIS 特有标记（在尾部数据块之前）
                    if (Contains(head, Encoding.ASCII.GetBytes("Nullsoft")) ||
                        Contains(tail, Encoding.ASCII.GetBytes("Nullsoft")))
                        return Tuple.Create("NSIS", "检测到 Nullsoft 标记，可用 7-Zip 解包。", 93);

                    // Inno 的 SetupLdr 标记
                    if (Contains(head, Encoding.ASCII.GetBytes("Inno Setup")) ||
                        Contains(tail, Encoding.ASCII.GetBytes("Inno Setup")))
                        return Tuple.Create("Inno Setup", "检测到 Inno Setup 标记，可用 innoextract 解包。", 93);

                    return null;
                }
            }
            catch { return null; }
        }

        static long IndexOf(byte[] hay, byte[] needle)
        {
            if (hay == null || needle == null || needle.Length == 0) return -1;
            int limit = hay.Length - needle.Length;
            for (int i = 0; i <= limit; i++)
            {
                if (hay[i] != needle[0]) continue;
                bool ok = true;
                for (int j = 1; j < needle.Length; j++)
                    if (hay[i + j] != needle[j]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }

        static bool Contains(byte[] hay, byte[] needle)
        {
            return IndexOf(hay, needle) >= 0;
        }

        static bool Contains(List<string> list, string v)
        {
            foreach (var s in list) if (string.Equals(s, v, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static string Trunc(string s, int n)
        {
            if (s == null) return "";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }
    }
}
