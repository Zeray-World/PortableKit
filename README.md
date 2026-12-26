# 便携工坊 PortableKit

**语言 / Language**: **简体中文** | [English](README.en.md)

把 Windows 安装包变成**双击即用、随拷随走**的绿色便携目录：
拖入安装包 → 结构特征分析 → 多策略自动解包 → 生成带注册表事务回滚的便携启动器。

![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-2563eb?logo=windows&logoColor=white)
![.NET](https://img.shields.io/badge/.NET%20Framework-4.x-512bd4?logo=dotnet&logoColor=white)
![UI](https://img.shields.io/badge/UI-WinForms-blue)
![License](https://img.shields.io/badge/License-MIT-green)
![Portable](https://img.shields.io/badge/portable-yes-brightgreen)

- 完整使用方式与原理说明 → [`docs/使用说明.md`](./docs/使用说明.md)
- 编译方式：直接运行 [`build.bat`](./build.bat)（使用 Windows 自带 .NET Framework 4.x 编译器，无需安装 Visual Studio）

---

## 这是什么

把一个安装包（`exe` / `msi` / `msix`）变成这样的目录：

```
应用名_便携版\
├─ App\              程序本体（解包结果）
├─ Data\             便携数据（重定向后的用户目录、缓存与临时目录）
├─ 应用名.exe        便携启动器 ← 双击这个
├─ portable.ini      启动配置，可手工修改
├─ 注册表补丁.reg     仅当有 HKLM/HKCR 系统级项时生成（UTF-16 LE，regedit 可直接导入）
├─ 导入注册表.bat     一键提权导入补丁
├─ 清理注册表.reg     卸载时清除补丁值
└─ 说明.md           本次生成的分析报告与使用说明
```

---

## 核心思路

### 1. 不认软件名，只认结构特征
代码里没有软件白名单或黑名单，只看可观测的结构事实：是否导入内核/驱动加载 API、是否导入 WFP 网络过滤接口、是否导出 `DllRegisterServer` 外壳扩展入口、是否带开机自启或机器码绑定字符串等。
压缩型安装包优先扫归档签名（7z / RAR / ZIP / CAB / NSIS / Inno），因为压缩正文里读字符串和导入表不可靠。

### 2. 没找到证据 ≠ 能行
只有确实观察到正面特征（不要求管理员、不导入服务注册 API、无外壳扩展、依赖面小等）才给最高结论；识别不出目标类型时结论降级为「仅供参考」，不乱给满分。

### 3. 注册表分三层处理，不乱留痕迹
| 类型 | 处理方式 |
|---|---|
| **HKCU 用户级项** | 启动器运行前写入（先快照），退出时事务回滚——**删值还删自己创建的空键，不污染系统** |
| **HKLM / HKCR 系统级项** | 生成 UTF-16 LE 编码的 `注册表补丁.reg` + 提权导入 `.bat` + 反向 `清理注册表.reg` |
| **服务 / 驱动 / 内核组件** | 分析阶段明确提示结构性障碍，由你决定是否继续 |

### 4. 多策略降级解包
- **Inno Setup**：`innoextract` 解包，自动提取 `install_script.iss` 里的 `[Registry]` 段与主程序线索
- **NSIS / 7z SFX / RAR SFX / CAB / 未知**：`7za` 通用解包，支持内层 `.7z` / `.msi` 递归解包（防自引用死循环）
- **MSI**：优先 `msiexec /a` 管理安装（失败可请求 UAC 提权），退回 7-Zip 直接展开
- **MSIX / APPX**：内置 ZIP 解压（防目录穿越，零第三方运行时依赖）

---

## 启动器配置（portable.ini）

```ini
[App]
Name=应用名
Exe=App\主程序.exe
Workdir=App
Args=
ShowConsole=0
ExitTimeoutMs=15000

[Portable]
RedirectProfile=1           ; 重定向 APPDATA / LOCALAPPDATA / USERPROFILE / TEMP 到 Data\
RedirectTemp=1
RegJournal=1                ; 启用注册表事务回滚

[Registry]
Op=HKCU|Software\某软件|Setting|REG_SZ|值
```

支持类型：`REG_SZ` / `REG_DWORD` / `REG_QWORD` / `REG_BINARY` / `REG_EXPAND_SZ` / `REG_MULTI_SZ`。
路径变量 `{ROOT}`、`{DATA}`、`{APP}` 由启动器运行时展开。
配置文件兼容 UTF-8（带/不带 BOM）、UTF-16 与中文系统默认 ANSI（GBK）编码。

### 启动器命令行

```bat
应用名.exe --dryrun     只校验配置与预写项（演练不启动）
应用名.exe --recover    查看上次异常退出遗留的事务日志供人工核对
```

---

## 构建与目录结构

环境要求：Windows 10/11（自带 .NET Framework 4.x）。第三方解包工具放在 `bin\`（`7za.exe`、`innoextract.exe` 及其依赖 DLL），`build.bat` 会自动把工具复制到 `dist\bin\`。

```bat
build.bat
```

```
src\
├─ Common\       Win32 P/Invoke 与子进程执行封装
├─ Analyzer\     手写 PE 解析器、结构信号规则与评分结论、报告生成
├─ Launcher\     便携启动器（环境重定向、注册表事务快照/回滚）
├─ Packer\       多策略解包引擎、.reg/.bat 生成器、打包流水线
└─ UI\           纯 WinForms 自绘界面（分析 / 打包 / 日志 / 设置）
```

## 许可证

本项目源码采用 **MIT** 许可证。
解包使用的独立工具 7-Zip（`7za.exe`，LGPL）与 innoextract（zlib/libpng）版权归各自作者所有，本仓库不包含这些二进制文件。
