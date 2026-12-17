using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DllTrace.Core;

/// <summary>
/// 系统环境信息：系统目录（按目标架构区分）、KnownDLLs 注册表、
/// "是否为系统组件" 的判定，以及 API Set（虚拟 DLL）识别。
/// </summary>
public static class SystemInfo
{
    /// <summary>Windows 目录，如 C:\Windows。</summary>
    public static string WindowsDir { get; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    /// <summary>64 位系统目录（x64 模块所在），如 C:\Windows\System32。</summary>
    public static string System32Dir { get; } = Path.Combine(WindowsDir, "System32");

    /// <summary>32 位兼容系统目录（x86 模块所在），如 C:\Windows\SysWOW64；32 位系统上不存在。</summary>
    public static string SysWow64Dir { get; } = Path.Combine(WindowsDir, "SysWOW64");

    /// <summary>PATH 环境变量中的搜索目录。</summary>
    public static IReadOnlyList<string> PathDirs { get; } = LoadPathDirs();

    /// <summary>KnownDLLs 集合（规范化为小写、含 .dll 后缀）。解析失败时为空集合，不影响整体功能。</summary>
    public static IReadOnlySet<string> KnownDlls { get; } = LoadKnownDlls();

    private static List<string> LoadPathDirs()
    {
        var result = new List<string>();
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return result;
        foreach (var part in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(part));
                if (Directory.Exists(full) && !result.Contains(full))
                    result.Add(full);
            }
            catch
            {
                // PATH 中存在非法项时跳过该目录
            }
        }
        return result;
    }

    private static HashSet<string> LoadKnownDlls()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager\KnownDLLs");
            if (key != null)
            {
                foreach (var valueName in key.GetValueNames())
                {
                    if (valueName.Equals("OperationStatus", StringComparison.OrdinalIgnoreCase)) continue;
                    if (key.GetValue(valueName) is string dll && !string.IsNullOrWhiteSpace(dll))
                    {
                        dll = dll.Trim().ToLowerInvariant();
                        if (!dll.EndsWith(".dll", StringComparison.Ordinal)) dll += ".dll";
                        set.Add(dll);
                    }
                }
            }
        }
        catch
        {
            // 读取注册表失败（如权限受限）时忽略，判定退化为仅按系统目录
        }
        return set;
    }

    /// <summary>API Set 虚拟 DLL（api-ms-win-* / ext-ms-*），由加载器映射到宿主 DLL，磁盘上没有对应文件。</summary>
    public static bool IsApiSetName(string dllName)
    {
        string n = dllName.ToLowerInvariant();
        return n.StartsWith("api-ms-", StringComparison.Ordinal)
            || n.StartsWith("ext-ms-", StringComparison.Ordinal);
    }

    /// <summary>目标架构对应的系统模块目录：64 位 exe 用 System32，32 位 exe 用 SysWOW64（如存在）。</summary>
    public static string GetSystemDirForArch(PeArch arch)
    {
        if (arch == PeArch.X86 && Directory.Exists(SysWow64Dir))
            return SysWow64Dir;
        return System32Dir;
    }

    /// <summary>
    /// 判定一个 DLL 是否为系统组件。核心标准: 是否为 Windows 原生自带——
    /// 后续安装进系统目录的 DLL (VC++ 运行库、第三方厂商组件、软件附带 DLL) 一律不算。
    /// 1) 是 API Set 虚拟 DLL 或命中 KnownDLLs 注册表 → 系统组件 (均为 OS 内置);
    /// 2) 命中可再分发包运行库命名模式 (mfc*/msvcp*/vcruntime* 等) → 非系统 (后续安装);
    /// 3) 文件位于 Windows 目录之外 → 非系统;
    /// 4) 文件位于 Windows 目录之内 → 再按"原生自带"判定: 版本资源中厂商不是
    ///    Microsoft 的 (显卡驱动、软件附带 DLL 等后续安装项) 不算系统组件。
    /// </summary>
    public static bool IsSystemComponent(string dllName, string? fullPath)
    {
        if (IsApiSetName(dllName)) return true;
        // 可再分发包运行库 (mfc140u.dll / msvcp140.dll / vcruntime140.dll 等):
        // 随应用安装程序进入系统目录, 但独立发布的程序在没有安装对应运行库的机器上无法加载,
        // 因此导出/最小启动集必须携带 —— 按"应用/第三方"对待, 不受 Windows 目录路径规则影响。
        if (IsRedistributableRuntime(dllName)) return false;
        if (KnownDlls.Contains(NormalizeName(dllName))) return true;
        if (!string.IsNullOrEmpty(fullPath))
        {
            try
            {
                var full = Path.GetFullPath(fullPath);
                var win = Path.GetFullPath(WindowsDir);
                bool inWindows = full.StartsWith(win.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                                                 StringComparison.OrdinalIgnoreCase);
                if (!inWindows) return false;
                return IsNativeWindowsFile(dllName, full);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// 判定 Windows 目录内的文件是否为 Windows 原生自带 (而非后续安装)。
    /// 判据: 版本资源中的厂商信息 (CompanyName)。Windows 原生组件的厂商为 Microsoft;
    /// 其他厂商 (显卡驱动、软件附带 DLL 等) 后续装进 System32 的不算系统组件,
    /// 导出/最小集时需要随程序携带。
    /// 无版本信息或读取失败时保守地按原生处理 (维持"系统组件"判定)。
    /// </summary>
    private static bool IsNativeWindowsFile(string dllName, string fullPath)
    {
        // 双保险: 命中可再分发包模式即使厂商是 Microsoft 也不是 OS 原生组件
        if (IsRedistributableRuntime(dllName)) return false;
        string? company = GetFileCompanyName(fullPath);
        if (!string.IsNullOrWhiteSpace(company) &&
            !company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>版本资源 CompanyName 缓存 (进程内), 避免对同一文件重复读取版本资源。</summary>
    private static readonly ConcurrentDictionary<string, string?> CompanyNameCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static string? GetFileCompanyName(string fullPath)
    {
        return CompanyNameCache.GetOrAdd(fullPath, p =>
        {
            try
            {
                return FileVersionInfo.GetVersionInfo(p).CompanyName;
            }
            catch
            {
                return null;
            }
        });
    }

    /// <summary>WinSxS 组件仓库目录（仅用于缺失 DLL 的仓库探测）。</summary>
    public static string WinSxSDir { get; } = Path.Combine(WindowsDir, "WinSxS");

    /// <summary>
    /// 已知"运行时按需加载"的 Windows 组件 (导入表登记但磁盘无文件, 由系统按需提供或功能未启用)。
    /// 静态分析无法区分"真缺失"与"按需加载", 这类条目不应计入缺失统计与导出警告。
    /// 经实机验证的条目才允许加入; 该列表可随版本扩充。
    /// </summary>
    private static readonly HashSet<string> KnownConditionalDlls = new(StringComparer.Ordinal)
    {
        // Windows 打印支持平台 (Print Support App) 的可选组件, 打印功能未配置时不存在于磁盘
        "pdmutilities.dll",
        // HVCI 文件信任组件, 部分系统仅存在于 WinSxS 仓库 (常规搜索未命中且仓库无对应版本时)
        "hvsifiletrust.dll",
    };

    /// <summary>是否为内置知识库中的"运行时按需加载"组件 (自动归类, 不计入缺失)。</summary>
    public static bool IsRuntimeConditional(string dllName) =>
        KnownConditionalDlls.Contains(NormalizeName(dllName));

    /// <summary>
    /// VC++ 可再分发包运行库的命名模式 (小写, 匹配 NormalizeName 后的名称)。
    /// 这些 DLL 随 VC++ Redistributable / 应用安装包进入 System32/SysWOW64,
    /// 但它们不是 Windows 自带组件 —— 未安装对应运行库的机器上不存在,
    /// 必须按"应用/第三方"对待并随程序导出。模式按官方命名惯例整理, 可随版本扩充。
    /// </summary>
    private static readonly Regex[] RedistributablePatterns =
    {
        new(@"^mfc\d+", RegexOptions.Compiled),        // mfc140u.dll / mfc140.dll / mfc140chs.dll / mfc42.dll
        new(@"^mfcm\d+", RegexOptions.Compiled),       // mfcm140u.dll (MFC 托管)
        new(@"^msvcp\d+", RegexOptions.Compiled),      // msvcp140.dll / msvcp140_1.dll / msvcp140_2.dll / msvcp60.dll
        new(@"^msvcr\d+", RegexOptions.Compiled),      // msvcr120.dll / msvcr100.dll / msvcr90d.dll
        new(@"^vcruntime\d+", RegexOptions.Compiled),  // vcruntime140.dll / vcruntime140_1.dll
        new(@"^concrt\d+", RegexOptions.Compiled),     // concrt140.dll (并发运行时)
        new(@"^vcamp\d+", RegexOptions.Compiled),      // vcamp140.dll (C++ AMP)
        new(@"^vcomp\d+", RegexOptions.Compiled),      // vcomp140.dll (OpenMP)
        new(@"^atl\d+", RegexOptions.Compiled),        // atl140.dll (ATL)
        new(@"^msvcm\d+", RegexOptions.Compiled),      // msvcm80.dll 等 (VC++ 托管 CRT)
        new(@"^d3dx9_\d+", RegexOptions.Compiled),     // d3dx9_43.dll 等 (旧版 DirectX 重发布包)
        new(@"^d3dx10_\d+", RegexOptions.Compiled),    // d3dx10_43.dll
        new(@"^d3dx11_\d+", RegexOptions.Compiled),    // d3dx11_43.dll
        new(@"^xinput1_\d+", RegexOptions.Compiled),   // xinput1_3.dll 等 (DirectX 重发布包)
        new(@"^xactengine", RegexOptions.Compiled),    // xactengine*.dll (XACT 音频重发布包)
    };

    /// <summary>是否为 VC++ / MFC 等可再分发包运行库 (目标机器不保证存在, 导出时必须携带)。</summary>
    public static bool IsRedistributableRuntime(string dllName)
    {
        string n = NormalizeName(dllName);
        foreach (var re in RedistributablePatterns)
            if (re.IsMatch(n)) return true;
        return false;
    }

    /// <summary>WinSxS 探测结果缓存（进程内），避免对同一个缺失名反复扫描数千个组件目录。</summary>
    private static readonly ConcurrentDictionary<string, string?> WinSxSCache = new(StringComparer.Ordinal);

    /// <summary>
    /// WinSxS 顶层组件目录清单缓存 (进程内, 惰性加载)。
    /// 没有它, 每个缺失 DLL 都要重新枚举上万个目录, 多个缺失时会成倍变慢。
    /// </summary>
    private static readonly Lazy<string[]> WinSxSComponentDirs = new(LoadWinSxSComponentDirs);

    private static string[] LoadWinSxSComponentDirs()
    {
        try
        {
            return Directory.EnumerateDirectories(WinSxSDir)
                .Select(d => Path.GetFileName(d) ?? string.Empty)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 在 WinSxS 组件仓库中按目标架构探测 DLL。
    /// 背景: 部分 Windows 组件 (如 HvsiFileTrust.dll) 只存在于 WinSxS 仓库, 由系统运行时
    /// 按需投影, 不出现在 System32/SysWOW64 —— 静态分析若不探测仓库会把它们误报为缺失。
    /// 组件目录前缀: amd64_=x64, x86_/wow64_=x86, arm64_=ARM64。仅当常规搜索失败时调用。
    /// 返回命中文件的完整路径; 未命中返回 null。
    /// </summary>
    public static string? ProbeWinSxS(string dllName, PeArch arch)
    {
        if (!Directory.Exists(WinSxSDir)) return null;
        string key = $"{arch}|{SystemInfo.NormalizeName(dllName)}";
        return WinSxSCache.GetOrAdd(key, _ =>
        {
            string?[] prefixes = arch switch
            {
                PeArch.X64   => new string?[] { "amd64_" },
                PeArch.X86   => new string?[] { "x86_", "wow64_" },
                PeArch.ARM64 => new string?[] { "arm64_" },
                _            => new string?[] { "amd64_", "x86_", "wow64_", "arm64_" },
            };
            try
            {
                foreach (var name in WinSxSComponentDirs.Value)
                {
                    bool prefixOk = false;
                    foreach (var p in prefixes)
                        if (p != null && name != null && name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { prefixOk = true; break; }
                    if (!prefixOk) continue;
                    string dir = Path.Combine(WinSxSDir, name!);
                    // 组件目录及其影子子目录 (f/ r/) 中都可能存在文件
                    string direct = Path.Combine(dir, dllName);
                    if (File.Exists(direct)) return direct;
                }
            }
            catch
            {
                // 仓库扫描中断/权限不足时按未命中处理
            }
            return null;
        });
    }

    /// <summary>名称规范化：去空格、转小写、补 .dll 后缀，用作去重键。</summary>
    public static string NormalizeName(string dllName)
    {
        string n = dllName.Trim().ToLowerInvariant();
        if (!n.EndsWith(".dll", StringComparison.Ordinal)) n += ".dll";
        return n;
    }
}
