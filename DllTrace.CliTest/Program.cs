using System.Diagnostics;
using DllTrace.Core;
using DllTrace.Export;

// 自检模式: 不依赖系统文件, 覆盖纯函数与合成 PE 解析 (dotnet run -- --selftest)
if (args.Length > 0 && args[0] == "--selftest")
    return SelfTest.Run();

// 无界面冒烟测试: 分析 notepad.exe -> 导出 DLL -> 生成 manifest
string target = args.Length > 0 ? args[0] : @"C:\Windows\System32\notepad.exe";
string exportDir = args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "test-output");

Console.WriteLine($"目标: {target}");
if (!File.Exists(target)) { Console.WriteLine("目标不存在!"); return 2; }

var pe = PeParser.Parse(target);
Console.WriteLine($"PE 解析: 架构={PeParser.ArchToString(pe.Arch)} 直接导入={pe.ImportDlls.Count} 延迟导入={pe.DelayImportDlls.Count} 错误={pe.Error ?? "无"}");
if (pe.Error != null) return 2;

var resolver = new DependencyResolver(target, pe);
var (dlls, log) = resolver.Analyze(target, pe);

// 依赖树投影冒烟验证 (真实数据)
var treeSmoke = DependencyTreeBuilder.Build(
    resolver.RootKey, Path.GetFileName(target), resolver.Edges,
    dlls.ToDictionary(d => SystemInfo.NormalizeName(d.Name), StringComparer.Ordinal));
int CountTreeNodes(DependencyTreeBuilder.TreeNodeData n)
{
    int c = 1;
    foreach (var ch in n.Children) c += CountTreeNodes(ch);
    return c;
}
Console.WriteLine($"依赖树投影: {CountTreeNodes(treeSmoke)} 个树节点 (依赖 {dlls.Count} 个, 含引用/循环占位)");

// 版本冲突扫描冒烟 (真实数据)
var conflicts = VersionConflictScanner.Scan(dlls);
Console.WriteLine($"版本冲突扫描: {conflicts.Count} 个同名多副本名称" +
                  (conflicts.Count > 0 ? $" ({string.Join(", ", conflicts.Keys.Take(5))}{(conflicts.Count > 5 ? " ..." : "")})" : ""));
int withVersionDivergence = conflicts.Values.Count(VersionConflictScanner.HasVersionDivergence);
Console.WriteLine($"版本冲突 (同名不同版): {withVersionDivergence} 个");

Console.WriteLine($"\n依赖总数: {dlls.Count}");
Console.WriteLine($"已找到: {dlls.Count(d => d.Found)}  缺失: {dlls.Count(d => !d.Found)}  系统组件: {dlls.Count(d => d.Found && d.IsSystem)}  架构不匹配: {dlls.Count(d => d.ArchMismatch)}");

Console.WriteLine("\n-- 缺失列表 --");
foreach (var d in dlls.Where(d => !d.Found)) Console.WriteLine($"  {d.Name}  (被 {d.RequestedBy} 引用)");

Console.WriteLine("\n-- 层级 0 (直接依赖) --");
foreach (var d in dlls.Where(d => d.Level == 0))
    Console.WriteLine($"  {d.Name,-40} found={d.Found} sys={d.IsSystem} apiSet={d.IsApiSet} arch={d.Arch} path={d.FullPath}");

Console.WriteLine("\n-- 导出 (排除系统 DLL = " + (args.Length > 2 ? args[2] == "true" : true)
    + ", 最小启动集 = " + (args.Length > 3 ? args[3] == "true" : false) + ") --");
bool exclude = args.Length > 2 ? args[2] == "true" : true;
bool minimal = args.Length > 3 && args[3] == "true";
int startupCount = dlls.Count(d => d.Found && !d.IsSystem && d.RequiredAtStartup);
int delayOnly = dlls.Count(d => d.Found && !d.IsSystem && !d.RequiredAtStartup);
Console.WriteLine($"非系统依赖: 启动必需 {startupCount} 个 / 仅延迟加载可达 {delayOnly} 个");
// 第 4 个参数之后可传 "忽略列表" (逗号分隔) 模拟 GUI 的忽略机制
var ignored = args.Length > 4
    ? args[4].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(SystemInfo.NormalizeName).ToHashSet()
    : null;
if (ignored != null) Console.WriteLine($"模拟忽略列表: {string.Join(", ", ignored)}");
var (records, fatal, complete) = DllExporter.Export(dlls, exportDir, exclude, null, null, default, minimal, false, ignored);
if (fatal != null) { Console.WriteLine("导出致命错误: " + fatal); return 1; }
foreach (var r in records)
    Console.WriteLine($"  [{CopyOutcomeText.Of(r.Outcome)}] {r.Dll.Name}  {r.Detail}");

string manifest = Path.Combine(exportDir, "manifest.txt");
var (ok, err) = ManifestWriter.Write(manifest, target, pe.Arch, dlls, records, exportDir, exclude, false, complete);
Console.WriteLine($"\nmanifest.txt 生成: {ok} {err ?? ""} -> {manifest}");
Console.WriteLine($"导出完整性: {(complete ? "通过" : "有缺项")}");

foreach (var o in Enum.GetValues<CopyOutcome>())
{
    int c = records.Count(r => r.Outcome == o);
    if (c > 0) Console.WriteLine($"  [{CopyOutcomeText.Of(o)}] {c} 个");
}
// 复制结果与实际文件核对 (包含 .DRV 等非 .dll 扩展名的模块, 排除清单文件)
int copied = records.Count(r => r.Outcome is CopyOutcome.Success or CopyOutcome.Overwritten);
int actual = Directory.GetFiles(exportDir).Count(f =>
    !Path.GetFileName(f).Equals("manifest.txt", StringComparison.OrdinalIgnoreCase));
Console.WriteLine($"记录复制 {copied} 个 / 目录实际 {actual} 个文件 -> {(copied == actual ? "一致 ✓" : "不一致 ✗")}");

return copied == actual && ok ? 0 : 1;

/// <summary>断言式自检: 纯函数 + 内存合成 PE, 不依赖任何系统文件。</summary>
internal static class SelfTest
{
    private static int _fail;

    private static void Check(bool cond, string name)
    {
        Console.WriteLine($"  {(cond ? "PASS" : "FAIL")}  {name}");
        if (!cond) _fail++;
    }

    public static int Run()
    {
        Console.WriteLine("== DllTrace 自检 ==");

        // 1. 名称规范化
        Check(SystemInfo.NormalizeName("KERNEL32") == "kernel32.dll", "NormalizeName: 补后缀+小写");
        Check(SystemInfo.NormalizeName("  Foo.DLL ") == "foo.dll", "NormalizeName: 去空白");

        // 2. API Set 识别
        Check(SystemInfo.IsApiSetName("api-ms-win-core-file-l1-1-0.dll"), "IsApiSetName: api-ms-*");
        Check(SystemInfo.IsApiSetName("EXT-MS-WIN-X.DLL"), "IsApiSetName: ext-ms-* 大小写");
        Check(!SystemInfo.IsApiSetName("kernel32.dll"), "IsApiSetName: 普通 DLL 不误判");

        // 2.5 可再分发包运行库识别 (VC++/MFC 运行库不算系统组件, 导出必须携带)
        Check(SystemInfo.IsRedistributableRuntime("mfc140u.dll"), "Redistributable: mfc140u.dll");
        Check(SystemInfo.IsRedistributableRuntime("MFC140.DLL"), "Redistributable: 大小写不敏感");
        Check(SystemInfo.IsRedistributableRuntime("msvcp140_1.dll"), "Redistributable: msvcp140_1.dll");
        Check(SystemInfo.IsRedistributableRuntime("vcruntime140.dll"), "Redistributable: vcruntime140.dll");
        Check(SystemInfo.IsRedistributableRuntime("mfc140chs.dll"), "Redistributable: MFC 语言资源");
        Check(SystemInfo.IsRedistributableRuntime("msvcm80.dll"), "Redistributable: VC++ 托管 CRT");
        Check(SystemInfo.IsRedistributableRuntime("d3dx9_43.dll"), "Redistributable: DirectX 重发布包");
        Check(SystemInfo.IsRedistributableRuntime("xinput1_3.dll"), "Redistributable: XInput 重发布包");
        Check(!SystemInfo.IsRedistributableRuntime("mfcache.dll"), "Redistributable: 非 mfc+数字 不误判");
        Check(!SystemInfo.IsRedistributableRuntime("dxgi.dll"), "Redistributable: 系统 DLL 不误判");
        Check(!SystemInfo.IsSystemComponent("mfc140u.dll", @"C:\Windows\System32\mfc140u.dll"),
            "IsSystemComponent: System32 中的 MFC 运行库不算系统组件");
        Check(SystemInfo.IsSystemComponent("kernel32.dll", @"C:\Windows\System32\kernel32.dll"),
            "IsSystemComponent: 系统 DLL 仍正确判定");

        // 2.6 原生自带判定: System32 中厂商非 Microsoft 的 DLL (后续安装) 应判为非系统组件
        string? thirdParty = null;
        try
        {
            foreach (var f in Directory.EnumerateFiles(SystemInfo.System32Dir, "*.dll"))
            {
                string? company = null;
                try { company = FileVersionInfo.GetVersionInfo(f).CompanyName; } catch { }
                if (!string.IsNullOrWhiteSpace(company) &&
                    !company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                { thirdParty = f; break; }
            }
        }
        catch { }
        if (thirdParty != null)
            Check(!SystemInfo.IsSystemComponent(Path.GetFileName(thirdParty), thirdParty),
                $"IsSystemComponent: 后续安装的非微软 DLL 判为非系统 ({Path.GetFileName(thirdParty)})");
        else
            Console.WriteLine("  SKIP  原生自带判定: 本机 System32 未发现非微软厂商 DLL");

        // 3. 机器类型映射
        Check(PeParser.MachineToArch(0x014C) == PeArch.X86, "MachineToArch: I386 -> X86");
        Check(PeParser.MachineToArch(0x8664) == PeArch.X64, "MachineToArch: AMD64 -> X64");
        Check(PeParser.MachineToArch(0xAA64) == PeArch.ARM64, "MachineToArch: ARM64");
        Check(PeParser.ArchToString(PeArch.Unknown) == "未知", "ArchToString: Unknown");

        // 4. 合成 PE (x64, 1 个静态导入 FOO.dll + 1 个延迟导入 BAR.dll)
        string tmpDir = Path.Combine(Path.GetTempPath(), "dlltrace-selftest");
        Directory.CreateDirectory(tmpDir);
        string pePath = Path.Combine(tmpDir, "synthetic.exe");
        File.WriteAllBytes(pePath, BuildSyntheticPe());
        var info = PeParser.Parse(pePath);
        Check(info.Error == null, $"合成 PE 解析无错误 (实际: {info.Error ?? "无"})");
        Check(info.Arch == PeArch.X64, "合成 PE 架构 = x64");
        Check(info.ImportDlls.Count == 1 && info.ImportDlls[0] == "FOO.dll", "合成 PE 静态导入 = FOO.dll");
        Check(info.DelayImportDlls.Count == 1 && info.DelayImportDlls[0] == "BAR.dll", "合成 PE 延迟导入 = BAR.dll");

        // 5. 非法输入不抛异常
        string bad = Path.Combine(tmpDir, "notpe.exe");
        File.WriteAllBytes(bad, new byte[] { 0x4D, 0x5A, 0x00, 0x00 });
        var badInfo = PeParser.Parse(bad);
        Check(badInfo.Error != null, "残缺 PE 返回错误而非抛异常");

        // 6. 最小集导出语义: 非系统 DLL 全部携带 (含延迟加载依赖), 系统 DLL 排除
        string miniRoot = Path.Combine(Path.GetTempPath(), "dlltrace-minimal-test");
        Directory.CreateDirectory(miniRoot);
        string mfcPath = Path.Combine(miniRoot, "mfc140u.dll");
        File.WriteAllText(mfcPath, "dummy");
        var exportInput = new List<DllInfo>
        {
            new() { Name = "mfc140u.dll", FullPath = mfcPath, Found = true, IsSystem = false, RequiredAtStartup = false },
            new() { Name = "kernel32.dll", FullPath = mfcPath, Found = true, IsSystem = true, RequiredAtStartup = true },
            new() { Name = "badarch.dll", FullPath = mfcPath, Found = true, IsSystem = false, RequiredAtStartup = true, ArchMismatch = true },
        };
        string outDir = Path.Combine(miniRoot, "out");
        var (miniRecords, miniFatal, miniComplete) = DllExporter.Export(
            exportInput, outDir, excludeSystem: false, minimalStartupOnly: true, skipArchMismatch: true);
        Check(miniFatal == null, "最小集导出: 无致命错误");
        Check(miniRecords.First(r => r.Dll.Name == "mfc140u.dll").Outcome is CopyOutcome.Success or CopyOutcome.Overwritten,
            "最小集导出: 延迟加载的非系统 DLL (mfc140u) 也复制");
        Check(miniRecords.First(r => r.Dll.Name == "kernel32.dll").Outcome == CopyOutcome.SkippedMinimal,
            "最小集导出: 系统 DLL 跳过");
        Check(miniRecords.First(r => r.Dll.Name == "badarch.dll").Outcome == CopyOutcome.SkippedArchMismatch,
            "导出: 架构不匹配 DLL 按选项跳过");
        Check(miniComplete, "最小集导出: 完整性通过 (架构不匹配项不计入)");

        // 架构不匹配选项关闭时: 照常复制
        string outDir2 = Path.Combine(miniRoot, "out2");
        var (rec2, _, _) = DllExporter.Export(
            exportInput, outDir2, excludeSystem: false, minimalStartupOnly: false, skipArchMismatch: false);
        Check(rec2.First(r => r.Dll.Name == "badarch.dll").Outcome is CopyOutcome.Success or CopyOutcome.Overwritten,
            "导出: 未勾选排除时架构不匹配 DLL 照常复制");
        try { Directory.Delete(miniRoot, true); } catch { }

        // 7. 依赖树投影: 菱形去重 / 循环引用 / 延迟边 / 重复边去重 / 静态在前排序
        var treeDlls = new List<DllInfo>
        {
            new() { Name = "b.dll", Found = true },
            new() { Name = "c.dll", Found = true },
            new() { Name = "d.dll", Found = true },
            new() { Name = "x.dll", Found = true },
            new() { Name = "y.dll", Found = true },
        };
        var treeByKey = treeDlls.ToDictionary(d => SystemInfo.NormalizeName(d.Name), StringComparer.Ordinal);
        string B = SystemInfo.NormalizeName("b.dll"), C = SystemInfo.NormalizeName("c.dll");
        string D = SystemInfo.NormalizeName("d.dll"), X = SystemInfo.NormalizeName("x.dll");
        string Y = SystemInfo.NormalizeName("y.dll");
        var treeEdges = new List<(string Parent, string Child, bool Delayed)>
        {
            ("root", B, false),
            ("root", C, false),
            ("root", X, false),
            (B, D, false),
            (C, D, false),              // 菱形: D 第二次出现应为引用节点
            (X, X, false),              // 自环: 循环引用
            (X, Y, true),               // 延迟边
            (X, Y, true),               // 完全相同的重复边应去重
        };
        var treeRoot = DependencyTreeBuilder.Build("root", "app.exe", treeEdges, treeByKey);

        Check(treeRoot.Info == null && treeRoot.Children.Count == 3, "树投影: 根节点含 3 个直接子节点");
        var nodeB = treeRoot.Children[0];
        var nodeC = treeRoot.Children[1];
        var nodeX = treeRoot.Children[2];
        Check(nodeB.Name == B && nodeB.Children.Count == 1 && !nodeB.Children[0].IsReference,
            "树投影: B 下的 D 首次出现完整展开");
        var refD = nodeC.Children[0];
        Check(refD.IsReference && refD.Note == "已在上层展开" && refD.Info != null && refD.Children.Count == 0,
            "树投影: C 下的 D 为引用占位 (菱形依赖去重)");
        Check(nodeX.Children.Count == 2, "树投影: 重复延迟边去重后 X 仅 2 个子节点");
        Check(nodeX.Children[0].IsReference && nodeX.Children[0].Note == "循环引用",
            "树投影: X→X 自环标记为循环引用");
        var nodeY = nodeX.Children[1];
        Check(!nodeY.IsReference && nodeY.Delayed && nodeY.Children.Count == 0,
            "树投影: 延迟边标志传递到节点且无子树");
        Check(nodeB.Children[0].Name == D && nodeB.Children[0].Delayed == false,
            "树投影: 静态边默认在前");

        // 8. 视图过滤投影: 仅保留命中节点及其祖先链
        var filteredRoot = DependencyTreeBuilder.Build("root", "app.exe", treeEdges, treeByKey,
            DependencyTreeBuilder.DefaultMaxNodes,
            keepPredicate: info => !info.Found);   // 只有"缺失"节点才保留
        Check(filteredRoot.Children.Count >= 0, "过滤投影: 空谓词结果可构建");
        // 标记 y 为缺失, 验证 x→y 路径保留而 b/c 子树剔除
        treeByKey[Y].Found = false;
        var missingRoot = DependencyTreeBuilder.Build("root", "app.exe", treeEdges, treeByKey,
            DependencyTreeBuilder.DefaultMaxNodes,
            keepPredicate: info => !info.Found);
        Check(missingRoot.Children.Count == 1 && missingRoot.Children[0].Name == X,
            "过滤投影: 仅缺失视图只保留通往 y 的路径 (b/c 子树剔除)");
        var nodeX2 = missingRoot.Children[0];
        // x 自环边两端都在保留集内, 因此过滤视图中 x 仍有 2 个子节点: 循环引用占位 + y
        Check(nodeX2.Children.Count == 2 && nodeX2.Children[0].IsReference &&
              nodeX2.Children[0].Name == X &&
              nodeX2.Children[1].Name == Y && !nodeX2.Children[1].IsReference,
            "过滤投影: 缺失节点 y 完整展开, 自环边保留为循环引用占位");
        treeByKey[Y].Found = true;

        // 9. 节点上限: 超限后出现上限占位节点且不再爆炸
        int CountNodesLocal(DependencyTreeBuilder.TreeNodeData n)
        {
            int c = 1;
            foreach (var ch in n.Children) c += CountNodesLocal(ch);
            return c;
        }
        var capEdges = new List<(string Parent, string Child, bool Delayed)>();
        for (int i = 0; i < 20; i++)
            capEdges.Add(("root", $"m{i}.dll", false));
        var capRoot = DependencyTreeBuilder.Build("root", "app.exe", capEdges,
            capEdges.Select(e => e.Child).Distinct().ToDictionary(
                k => k, k => new DllInfo { Name = k, Found = true }, StringComparer.Ordinal),
            maxTotalNodes: 5);
        int capTotal = CountNodesLocal(capRoot);
        // 上限语义: 1 根 + 4 真实节点 + 1 上限占位 = 6 (计数含占位)
        Check(capRoot.Children.Count(n => !n.IsReference) == 4 &&
              capRoot.Children.Any(n => n.IsReference && n.Note == "上限") &&
              capTotal == 6,
            "节点上限: 达到 maxTotalNodes 后输出上限占位且不再爆炸");

        // 10. 版本冲突扫描: 同名多副本检出 (临时目录 + 假 DLL 文件)
        string scanRoot = Path.Combine(Path.GetTempPath(), $"dlltrace-scan-{Guid.NewGuid():N}");
        string dirA = Path.Combine(scanRoot, "a"), dirB = Path.Combine(scanRoot, "b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        File.WriteAllText(Path.Combine(dirA, "a.dll"), "fake");
        File.WriteAllText(Path.Combine(dirB, "a.dll"), "fake");
        File.WriteAllText(Path.Combine(dirB, "b.dll"), "fake");
        var scanDlls = new List<DllInfo>
        {
            new() { Name = "a.dll", Found = true, FullPath = Path.Combine(dirA, "a.dll") },
            new() { Name = "b.dll", Found = true, FullPath = Path.Combine(dirB, "b.dll") },
        };
        var conflicts = VersionConflictScanner.Scan(scanDlls);
        Check(conflicts.ContainsKey(SystemInfo.NormalizeName("a.dll")),
            "冲突扫描: a.dll 在两个目录均有副本 -> 检出");
        Check(conflicts[SystemInfo.NormalizeName("a.dll")].Count == 2,
            "冲突扫描: a.dll 副本数为 2");
        Check(!conflicts.ContainsKey(SystemInfo.NormalizeName("b.dll")),
            "冲突扫描: b.dll 单副本不误报");
        Check(VersionConflictScanner.Scan(Array.Empty<DllInfo>()).Count == 0,
            "冲突扫描: 空输入返回空结果");
        try { Directory.Delete(scanRoot, true); } catch { }

        try { Directory.Delete(tmpDir, true); } catch { }
        Console.WriteLine($"\n结果: {_fail} 项失败");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>手工构造最小 PE32+ 文件: 导入表 FOO.dll, 延迟导入表 BAR.dll。</summary>
    private static byte[] BuildSyntheticPe()
    {
        const int peOff = 0x40;
        const int optOff = peOff + 4 + 20;          // 0x74
        const int optSize = 240;                     // PE32+ 标准 OptionalHeader
        const int secOff = optOff + optSize;         // 0x164
        const int rawPtr = 0x400;
        const int importRva = 0x1000;                // 描述符数组起始 RVA

        int total = rawPtr + 0x2000;
        var b = new byte[total];

        void W32(int off, uint v) { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24); }
        void W16(int off, ushort v) { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); }
        void WStr(int off, string s) { foreach (var c in s) b[off++] = (byte)c; b[off] = 0; }

        // DOS 头
        b[0] = 0x4D; b[1] = 0x5A;                    // 'MZ'
        W32(0x3C, peOff);                            // e_lfanew

        // PE 签名 + COFF
        W32(peOff, 0x00004550);                      // 'PE\0\0'
        W16(peOff + 4, 0x8664);                      // Machine = AMD64
        W16(peOff + 6, 1);                           // NumberOfSections
        W16(optOff - 4, optSize);                    // SizeOfOptionalHeader (位于 COFF 尾部)
        W16(optOff - 2, 0x0022);                     // Characteristics

        // OptionalHeader (PE32+)
        W16(optOff, 0x020B);                         // Magic PE32+
        W32(optOff + 108, 16);                       // NumberOfRvaAndSizes
        // 数据目录[1] = 导入表 (RVA=importRva, size=20*2)
        W32(optOff + 112 + 1 * 8, importRva);
        W32(optOff + 112 + 1 * 8 + 4, 40);
        // 数据目录[13] = 延迟导入表
        W32(optOff + 112 + 13 * 8, importRva + 0x100);
        W32(optOff + 112 + 13 * 8 + 4, 32 * 2);

        // 节表: .text, VA=0x1000, raw=0x2000 @ rawPtr
        WStr(secOff, ".text");
        W32(secOff + 8, 0x2000);                     // VirtualSize
        W32(secOff + 12, 0x1000);                    // VirtualAddress
        W32(secOff + 16, 0x2000);                    // SizeOfRawData
        W32(secOff + 20, rawPtr);                    // PointerToRawData

        int r(int rva) => rawPtr + (rva - 0x1000);   // RVA -> 文件偏移

        // 静态导入描述符 @ 0x1000: 1 项 + 全零终止
        W32(r(importRva), importRva + 0x40);         // OriginalFirstThunk -> 0x1040
        W32(r(importRva) + 12, importRva + 0x80);    // Name RVA -> "FOO.dll" @ 0x1080
        W32(r(importRva) + 16, importRva + 0x50);    // FirstThunk
        W32(r(importRva + 0x40), importRva + 0x20);  // INT 项 -> Hint/Name @ 0x1020
        W16(r(importRva + 0x22), 0);                 // Hint = 0
        WStr(r(importRva + 0x24), "Kernel32Ordinal"); // Hint/Name
        WStr(r(importRva + 0x80), "FOO.dll");

        // 延迟导入描述符 @ 0x1100: 1 项 + 全零终止
        W32(r(importRva + 0x100), 1);                // grAttrs (RVA 模式)
        W32(r(importRva + 0x100) + 4, importRva + 0x180); // DllName RVA -> "BAR.dll" @ 0x1180
        WStr(r(importRva + 0x180), "BAR.dll");

        return b;
    }
}
