using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DllTrace.Core;

namespace DllTrace.Export;

/// <summary>生成 manifest.txt 依赖清单。</summary>
public static class ManifestWriter
{
    /// <summary>
    /// 把分析结果 + 复制结果写成清单文件。
    /// </summary>
    /// <param name="savePath">清单保存路径。</param>
    /// <param name="exePath">被分析的 exe。</param>
    /// <param name="exeArch">exe 架构。</param>
    /// <param name="dlls">依赖列表。</param>
    /// <param name="copyRecords">复制记录（导出前调用时传 null）。</param>
    /// <param name="exportDir">导出目录（未导出时为 null）。</param>
    /// <param name="excludeSystem">是否排除了系统 DLL。</param>
    /// <param name="exeCopied">是否同时复制了主程序。</param>
    /// <param name="exportComplete">导出完整性：非系统依赖是否已全部就位于导出目录。</param>
    /// <param name="scopeDescription">导出范围描述（跟随界面筛选时为筛选条件的可读文本）。</param>
    /// <param name="ignoredMissing">用户标记为可忽略的缺失 DLL 名称（规范化小写）。</param>
    /// <param name="minimalMode">是否为最小启动集模式（排除延迟加载依赖）。</param>
    public static (bool Ok, string? Error) Write(
        string savePath,
        string exePath,
        PeArch exeArch,
        IReadOnlyList<DllInfo> dlls,
        IReadOnlyList<CopyRecord>? copyRecords,
        string? exportDir,
        bool excludeSystem,
        bool exeCopied = false,
        bool exportComplete = true,
        string? scopeDescription = null,
        IReadOnlyCollection<string>? ignoredMissing = null,
        bool minimalMode = false,
        bool skipArchMismatch = false)
    {
        try
        {
            var sb = new StringBuilder(8192);
            string line = new('=', 72);
            string thin = new('-', 72);

            sb.AppendLine(line);
            sb.AppendLine(" DLL 依赖分析清单 (DllTrace)");
            sb.AppendLine(line);
            sb.AppendLine($"生成时间   : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"分析目标   : {exePath}");
            sb.AppendLine($"目标架构   : {PeParser.ArchToString(exeArch)}");
            if (exportDir != null)
            {
                sb.AppendLine($"导出目录   : {exportDir}");
                sb.AppendLine($"排除系统DLL: {(excludeSystem ? "是" : "否")}");
                sb.AppendLine($"包含主程序 : {(exeCopied ? "是 (导出目录可直接运行)" : "否")}");
                if (!string.IsNullOrEmpty(scopeDescription))
                    sb.AppendLine($"导出范围   : {scopeDescription}");
                if (minimalMode)
                    sb.AppendLine("导出模式   : 最小启动集 (排除延迟加载依赖, 使用对应功能时需另行提供)");
            }
            sb.AppendLine($"清单条目数 : {dlls.Count}");
            sb.AppendLine(thin);

            int found = dlls.Count(d => d.Found);
            int conditional = dlls.Count(d => d.KnownConditional);
            int missing = dlls.Count(d => !d.Found && !d.KnownConditional);
            int sysCount = dlls.Count(d => d.Found && d.IsSystem);
            int appCount = found - sysCount;
            int apiSetCount = dlls.Count(d => d.IsApiSet);
            int mismatch = dlls.Count(d => d.ArchMismatch);

            sb.AppendLine("[摘要]");
            sb.AppendLine($"依赖总数      : {dlls.Count}");
            sb.AppendLine($"  已找到      : {found}  (系统组件 {sysCount} + 应用/第三方 {appCount})");
            sb.AppendLine($"  其中 API Set: {apiSetCount}");
            sb.AppendLine($"  缺失        : {missing}" + (conditional > 0 ? $"  (另有 {conditional} 个已知的 Windows 按需加载组件, 见[缺失依赖]中的标记)" : ""));
            sb.AppendLine($"架构不匹配警告: {mismatch}");
            sb.AppendLine();

            if (missing + conditional > 0)
            {
                sb.AppendLine("[缺失依赖] —— 这些 DLL 未在任何搜索目录中找到");
                foreach (var d in dlls.Where(d => !d.Found))
                {
                    bool ignored = ignoredMissing != null && ignoredMissing.Contains(SystemInfo.NormalizeName(d.Name));
                    string tag = d.KnownConditional
                        ? "  [已知按需加载组件: Windows 运行时按需提供, 非缺失]"
                        : ignored ? "  [已忽略: 运行时按需加载]" : "";
                    sb.AppendLine($"  - {d.Name}  (被 {d.RequestedBy} 引用, 层级 {d.Level}){tag}");
                }
                sb.AppendLine();
            }

            if (mismatch > 0)
            {
                sb.AppendLine("[架构不匹配] —— 位数与主程序不一致，实际运行时无法加载");
                foreach (var d in dlls.Where(d => d.ArchMismatch))
                    sb.AppendLine($"  - {d.Name}: {PeParser.ArchToString(d.Arch)} vs 主程序 {PeParser.ArchToString(exeArch)}");
                sb.AppendLine();
            }

            sb.AppendLine("[详细清单] (按层级排序; 层级 0 = 直接依赖)");
            int idx = 1;
            foreach (var d in dlls)
            {
                sb.AppendLine($" {idx++}) {d.Name}");
                sb.AppendLine($"      层级/引用者 : {d.Level} / {d.RequestedBy}{(d.DelayLoaded ? "  [延迟加载]" : "")}");
                if (d.Found)
                {
                    sb.AppendLine($"      状态        : {d.Status}");
                    sb.AppendLine($"      路径        : {(string.IsNullOrEmpty(d.FullPath) ? "(API Set 虚拟名称)" : d.FullPath)}");
                    sb.AppendLine($"      类型        : {(d.IsApiSet ? "API Set 虚拟 DLL (系统)" : d.IsSystem ? "系统组件" : "应用/第三方")}");
                    sb.AppendLine($"      架构        : {PeParser.ArchToString(d.Arch)}{(d.ArchMismatch ? "  ⚠ 与主程序不匹配" : "")}");
                }
                else
                {
                    sb.AppendLine($"      状态        : {d.Status}");
                    sb.AppendLine($"      路径        : (未找到)");
                }
                if (!string.IsNullOrEmpty(d.Error))
                    sb.AppendLine($"      附注        : {d.Error}");

                if (copyRecords != null)
                {
                    var rec = copyRecords.FirstOrDefault(r =>
                        SystemInfo.NormalizeName(r.Dll.Name) == SystemInfo.NormalizeName(d.Name));
                    if (rec != null)
                        sb.AppendLine($"      复制结果    : {CopyOutcomeText.Of(rec.Outcome)}{(string.IsNullOrEmpty(rec.Detail) ? "" : $" - {rec.Detail}")}");
                }
            }

            if (copyRecords != null)
            {
                sb.AppendLine();
                sb.AppendLine("[复制结果汇总]");
                foreach (var o in Enum.GetValues<CopyOutcome>())
                {
                    int c = copyRecords.Count(r => r.Outcome == o);
                    if (c > 0) sb.AppendLine($"  {CopyOutcomeText.Of(o)}: {c}");
                }

                var failures = copyRecords.Where(r => r.Outcome is CopyOutcome.Failed or CopyOutcome.SourceMissing).ToList();
                if (failures.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("[失败记录]");
                    foreach (var f in failures)
                        sb.AppendLine($"  - {f.Dll.Name}: {f.Detail}");
                }

                sb.AppendLine();
                sb.AppendLine("[完整性校验] —— 导出目录能否直接配合主程序加载");
                // 口径: 只校验 "已找到的非系统依赖是否全部就位"(与 DllExporter.Complete 一致);
                // 分析阶段就缺失的依赖属于 [缺失依赖] 范畴, 在此单独提示, 不影响"复制完整性"结论。
                if (exportComplete)
                {
                    sb.AppendLine(minimalMode
                        ? "  通过: 程序运行所需的全部非系统依赖 (含 VC++/MFC 运行库与延迟加载依赖) 已就位, 目标机器无需预装运行库。"
                        : "  通过: 全部已找到的应用/第三方依赖均已就位。");
                    if (minimalMode)
                        sb.AppendLine("  说明: 最小集模式未复制系统组件, 目标机器需为同代 Windows (系统 DLL 由系统自行加载)。");
                    if (skipArchMismatch)
                    {
                        int skippedMismatch = copyRecords?.Count(r => r.Outcome == CopyOutcome.SkippedArchMismatch)
                                              ?? dlls.Count(d => d.ArchMismatch);
                        if (skippedMismatch > 0)
                            sb.AppendLine($"  说明: 按用户设置排除 {skippedMismatch} 个架构不匹配的 DLL (位数与主程序不一致, 实际运行时无法加载)。");
                    }
                    if (missing > 0)
                        sb.AppendLine($"  注意: 另有 {missing} 个依赖在分析阶段即缺失 (见上方[缺失依赖]), 目标机器上同样找不到它们。");
                    if (conditional > 0)
                        sb.AppendLine($"  说明: {conditional} 个已知的 Windows 按需加载组件未复制, 运行时由系统按需提供, 不影响完整性结论。");
                    if (excludeSystem)
                        sb.AppendLine("  说明: 系统 DLL 未复制, 目标机器需为同代 Windows (系统组件由系统自行加载)。");
                }
                else
                {
                    sb.AppendLine("  未完全通过, 以下已找到的非系统依赖不在导出目录中, 加载主程序时可能失败:");
                    foreach (var d in dlls)
                    {
                        if (d.Found && !d.IsSystem && !d.IsApiSet && !(skipArchMismatch && d.ArchMismatch))
                        {
                            string dest = Path.Combine(exportDir ?? "", Path.GetFileName(d.FullPath));
                            if (!File.Exists(dest))
                                sb.AppendLine($"    - {d.Name} (原路径: {d.FullPath})");
                        }
                    }
                    sb.AppendLine("  请将这些 DLL 一并放入导出目录, 或在装有对应组件的机器上运行。");
                }
            }

            sb.AppendLine();
            sb.AppendLine(thin);
            sb.AppendLine("说明: 本工具为纯静态分析, 只读取文件未执行目标程序。");
            sb.AppendLine("      搜索顺序为 应用目录 -> 对应位数系统目录 -> PATH; 不包含 SxS/清单重定向解析。");
            sb.AppendLine(line);

            File.WriteAllText(savePath, sb.ToString(), new UTF8Encoding(false));
            return (true, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "权限不足：无法写入清单文件 " + savePath);
        }
        catch (IOException ex)
        {
            return (false, "写入清单失败：" + ex.Message);
        }
        catch (Exception ex)
        {
            return (false, "生成清单异常：" + ex.Message);
        }
    }
}
